# 02-05 — Seller score composto (§2.4) + job de recálculo

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | dotnet-core-data |
| Depende de | 00-03 (entidade `Seller`, `AppDbContext`), 00-05 (Hangfire no Web), 02-04 (sellers populados pelo Worker.Marketplace) |
| Estimativa | 1d |
| Status | todo |

## Objetivo

Implementar em `ChinaMarket.Core` o cálculo **puro** do score composto do vendedor (`SellerScoreCalculator`) segundo §2.4, persistir em `seller.score` por meio de um job Hangfire recorrente (`SellerScoreRecalcJob`) que recalcula por plataforma usando o `max_sales` da plataforma, e cobrir os casos de borda com testes unitários.

## Contexto

- `docs/arquitetura.md` §2.4:
  ```
  seller_score = 0.5·rating_norm + 0.3·log10(sales_count+1)/log10(max_sales) + 0.2·min(reviews_count/500, 1)
  ```
- §2.2 `seller`: `rating NUMERIC(3,2)`, `reviews_count INT`, `sales_count INT`, `score NUMERIC(5,2)` ("score composto calculado"), `updated_at`.
- §2.3 `opportunity_score = 0.45·norm(margin_pct) + 0.35·norm(sold_count_30d) + 0.20·seller_score` — o seller score entra como componente 0..1 no 02-06.
- Agente `dotnet-core-data`: "Toda regra de negócio em Core deve ter teste"; classes de cálculo puras, sem I/O.

## Escopo

**Dentro**
- `SellerScoreCalculator` (estático/puro) em `src/ChinaMarket.Core/Scoring/`.
- Definição de `rating_norm` por plataforma (ML: `ratings.positive` já 0..1 → armazenado como `rating` 0..5; Shopee: `rating_star` 0..5) → `rating / 5`.
- `SellerScoreRecalcJob` no Web (`Jobs/`), cron a cada 6 h, com `max_sales` por plataforma calculado via percentil 99 (não o máximo absoluto, para não achatar a escala por outliers).
- Interpretação do score: valor 0..1 persistido como `NUMERIC(5,2)` (ex.: 0.73).

**Fora**
- Score do vendedor **fornecedor** (Rakumart/AliExpress usam a mesma fórmula mas são calculados na Fase 1 — se não, este job também os cobre sem alteração).
- UI de sellers.

## Tarefas

### 1. Calculadora pura

`src/ChinaMarket.Core/Scoring/SellerScoreCalculator.cs`
```csharp
namespace ChinaMarket.Core.Scoring;

public sealed record SellerScoreInput(decimal? Rating, int ReviewsCount, int SalesCount);

/// <summary>Score composto 0..1 do vendedor (arquitetura §2.4). Função pura, determinística.</summary>
public static class SellerScoreCalculator
{
    public const decimal WRating = 0.5m, WSales = 0.3m, WReviews = 0.2m;
    public const int ReviewsSaturation = 500;

    /// <param name="maxSales">Referência de saturação de vendas na plataforma (p99). Deve ser ≥ 1.</param>
    public static decimal Compute(SellerScoreInput s, int maxSales)
    {
        if (maxSales < 1) throw new ArgumentOutOfRangeException(nameof(maxSales), "maxSales deve ser ≥ 1");

        var ratingNorm  = Clamp01((s.Rating ?? 0m) / 5m);
        var salesNorm   = maxSales == 1
            ? (s.SalesCount > 0 ? 1m : 0m)                                    // log10(1)=0 → evitar divisão por zero
            : Clamp01((decimal)(Math.Log10(Math.Max(s.SalesCount, 0) + 1) / Math.Log10(maxSales)));
        var reviewsNorm = Clamp01((decimal)Math.Max(s.ReviewsCount, 0) / ReviewsSaturation);

        var score = WRating * ratingNorm + WSales * salesNorm + WReviews * reviewsNorm;
        return Math.Round(Clamp01(score), 4, MidpointRounding.AwayFromZero);
    }

    private static decimal Clamp01(decimal v) => v < 0m ? 0m : v > 1m ? 1m : v;
}
```
Decisões explicitadas no XML doc:
- `Rating == null` (vendedor sem avaliação) → `rating_norm = 0` (conservador; alternativa "média da plataforma" fica para o futuro).
- `sales_count > maxSales` (possível quando `maxSales` é p99) → clamp em 1.
- Valores negativos (dados sujos) tratados como 0.
- Resultado com 4 casas para cálculo; persiste-se `NUMERIC(5,2)` (2 casas) — arredondar só na gravação.

### 2. Job Hangfire

`src/ChinaMarket.Web/Jobs/SellerScoreRecalcJob.cs`
```csharp
public sealed class SellerScoreRecalcJob(IDbContextFactory<AppDbContext> factory, ILogger<SellerScoreRecalcJob> log)
{
    [AutomaticRetry(Attempts = 2)]
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public async Task RunAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var platformIds = await db.Platforms.AsNoTracking().Select(p => p.Id).ToListAsync(ct);

        foreach (var pid in platformIds)
        {
            var maxSales = await db.Database.SqlQuery<int>($"""
                SELECT COALESCE(percentile_cont(0.99) WITHIN GROUP (ORDER BY sales_count), 1)::int AS "Value"
                FROM seller WHERE platform_id = {pid} AND sales_count > 0
                """).FirstAsync(ct);
            maxSales = Math.Max(maxSales, 1);

            var page = 0; const int size = 2000; var updated = 0;
            while (true)
            {
                var batch = await db.Sellers.Where(s => s.PlatformId == pid).OrderBy(s => s.Id)
                                   .Skip(page * size).Take(size).ToListAsync(ct);
                if (batch.Count == 0) break;
                foreach (var s in batch)
                {
                    var score = Math.Round(SellerScoreCalculator.Compute(new(s.Rating, s.ReviewsCount, s.SalesCount), maxSales), 2);
                    if (s.Score != score) { s.Score = score; s.UpdatedAt = DateTimeOffset.UtcNow; updated++; }
                }
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                page++;
            }
            log.LogInformation("seller score: platform {Pid} maxSales(p99)={Max} updated={Upd}", pid, maxSales, updated);
        }
    }
}
```
Registro em `Program.cs` (Web): `RecurringJob.AddOrUpdate<SellerScoreRecalcJob>("seller-score-recalc", j => j.RunAsync(CancellationToken.None), "30 */6 * * *", new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo") });`

Encadeamento: o `OpportunityRecalcJob` (02-07) deve rodar **depois** deste (cron `0 */6` vs `30 */6`) ou ser disparado por `BackgroundJob.ContinueJobWith`.

### 3. Índice de apoio

Migration `AddSellerScoreIndex`: `CREATE INDEX ix_seller_platform_sales ON seller (platform_id, sales_count)` para o percentil.

## Critérios de aceite

- **Given** `Rating=5.0, Reviews=500, Sales=maxSales` **Then** `score = 1.0000`.
- **Given** `Rating=null, Reviews=0, Sales=0` **Then** `score = 0`.
- **Given** `Rating=4.0, Reviews=250, Sales=99` e `maxSales=10000` **Then** `0.5·0.8 + 0.3·(log10(100)/log10(10000)) + 0.2·0.5 = 0.40 + 0.3·0.5 + 0.10 = 0.6500`.
- **Given** `Sales=1000000` e `maxSales=10000` **Then** `sales_norm` clampado em 1 (score não ultrapassa 1).
- **Given** `Reviews=5000` **Then** componente de reviews = 0.2 (saturado).
- **Given** `maxSales=1` **Then** não lança; `Sales>0` → `sales_norm=1`, `Sales=0` → 0.
- **Given** `maxSales=0` **Then** `ArgumentOutOfRangeException`.
- **Given** 10.000 sellers no banco **When** job roda **Then** conclui < 60 s e `seller.score` preenchido para todos; segunda execução sem mudanças não altera `updated_at`.

## Testes

`tests/ChinaMarket.UnitTests/Scoring/SellerScoreCalculatorTests.cs` (xUnit + FluentAssertions):
```csharp
[Theory]
[InlineData(5.0, 500, 10000, 10000, 1.0000)]
[InlineData(null, 0, 0, 10000, 0.0000)]
[InlineData(4.0, 250, 99, 10000, 0.6500)]
[InlineData(4.5, 100, 999, 10000, 0.7150)]   // 0.45 + 0.3·(3/4)=0.225 + 0.2·0.2=0.04
[InlineData(3.0, 5000, 1000000, 10000, 0.8000)] // 0.30 + 0.3·1 + 0.2·1
[InlineData(5.0, 0, 0, 1, 0.5000)]
[InlineData(5.0, 0, 7, 1, 0.8000)]
[InlineData(-1.0, -5, -10, 10000, 0.0000)]
public void Compute_ReturnsExpected(double? rating, int reviews, int sales, int maxSales, decimal expected)
    => SellerScoreCalculator.Compute(new((decimal?)rating, reviews, sales), maxSales).Should().Be(expected);

[Fact] public void Compute_MaxSalesZero_Throws() => ...;
[Fact] public void Compute_IsMonotonicInSales() { /* score(s=10) <= score(s=100) <= score(s=1000) */ }
[Fact] public void Compute_NeverExceedsOne() { /* FsCheck ou loop aleatório 10k amostras */ }
```
`tests/ChinaMarket.UnitTests/Jobs/SellerScoreRecalcJobTests.cs` (Testcontainers Postgres, `[Trait("Category","Integration")]`): `PopulatesScoreForAllPlatforms`, `UsesP99NotMax` (insere 1 outlier com 1e7 vendas e verifica que vendedores medianos não ficam ~0), `IdempotentSecondRun`.

## Definition of Done

- [ ] `SellerScoreCalculator` em `src/ChinaMarket.Core/Scoring/` sem dependência de EF/IO, com XML docs das decisões de borda.
- [ ] `SellerScoreRecalcJob` registrado como recurring job `seller-score-recalc` (6 h, TZ São Paulo), com `DisableConcurrentExecution`.
- [ ] Migration `AddSellerScoreIndex` criada.
- [ ] Testes unitários (Theory acima) e de integração verdes: `dotnet test tests/ChinaMarket.UnitTests --filter Category!=Integration` e com Integration na CI.
- [ ] Pesos e saturação expostos como constantes públicas (reutilizados pelo 02-06).

## Riscos e observações

- Escalas diferentes por plataforma: ML `ratings.positive` (0..1) foi convertido para 0..5 no mapper do 02-01 — manter essa convenção documentada em `Seller.Rating` (sempre 0..5).
- `sales_count` no ML é `transactions.completed` (histórico total), na Shopee é `item_count`/vendas da loja quando disponível — escalas diferentes por plataforma justificam o `maxSales` por plataforma.
- Sem dados (`Rating=null`) o score tende a subestimar vendedores novos; aceitável pois a fórmula de oportunidade dá apenas 20% de peso.
- Se o volume de sellers crescer > 500 k, migrar para `UPDATE ... FROM` em SQL puro; por ora, paginação de 2.000 com `ChangeTracker.Clear()` basta.

# 02-06 — Câmbio (USD/CNY), regras fiscais/comissões versionadas e `MarginCalculator`

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | dotnet-core-data |
| Depende de | 00-03 (entidades/migrations), 00-05 (Hangfire), 00-07 (`IFxRateProvider` base + Redis + `fx_rate`), 02-05 (`SellerScoreCalculator` — componente do opportunity_score) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

1. Completar o `IFxRateProvider` para **USD→BRL e CNY→BRL** com fonte primária (AwesomeAPI) e fallback (PTAX/BCB), cache Redis 15 min e persistência em `fx_rate`.
2. Criar tabelas **`tax_rule`** e **`fee_rule`** versionadas por data (`valid_from`/`valid_to`) com seed inicial (Remessa Conforme, ICMS por dentro, comissões ML clássico/premium + custo fixo < R$79, Shopee 20% + R$4).
3. Implementar o **`MarginCalculator`** completo (§2.3) como serviço puro no Core com records de entrada/saída, incluindo `opportunity_score`, e provar os números com testes calculados à mão.

## Contexto

- `docs/arquitetura.md` §2.3 (fórmula completa) e nota: "Todas as alíquotas/comissões ficam em tabela `tax_rule` / `fee_rule` versionada por data, nunca hard-coded".
- §1.1 Scheduler: "câmbio a cada 15 min"; §2.1 `FX_RATE { pair "USDBRL|CNYBRL", rate, source, captured_at }`.
- §4.3 "Trava de câmbio: `fx_rate_locked`" — o calculator recebe a taxa por parâmetro, nunca consulta I/O.
- Agente `dotnet-core-data`: "`MarginCalculator` é classe pura, sem I/O; regras fiscais e de comissão vêm de `TaxRule`/`FeeRule` injetadas por parâmetro".

## Escopo

**Dentro**: entidades + migration + seed; `FxRateRefreshJob`; `AwesomeApiFxSource`, `BcbPtaxFxSource`, `CompositeFxRateProvider`; `MarginCalculator`, `MarginInput`, `MarginResult`, `OpportunityScoreCalculator`; `RuleSetProvider` (carrega regras vigentes numa data).
**Fora**: UI de edição (02-07), frete de saída real por transportadora (usa valor estimado de entrada), II por NCM (fora da Remessa Conforme).

## Tarefas

### 1. Entidades e migration `AddTaxAndFeeRules`

`src/ChinaMarket.Core/Entities/TaxRule.cs`
```csharp
public sealed class TaxRule
{
    public int Id { get; set; }
    public string Code { get; set; } = default!;          // II_LOW, II_HIGH, ICMS
    public string? Uf { get; set; }                        // null = nacional; "SC" = específico
    public decimal Rate { get; set; }                      // 0.20, 0.60, 0.17
    public TaxBaseMode BaseMode { get; set; }              // Outside (sobre base) | Inside ("por dentro": base/(1-rate))
    public decimal? ThresholdMinUsd { get; set; }          // II_HIGH: > 50
    public decimal? ThresholdMaxUsd { get; set; }          // II_LOW: ≤ 50
    public decimal DeductionUsd { get; set; }              // II_HIGH: 20
    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public string? Notes { get; set; }
}
public enum TaxBaseMode { Outside, Inside }

public sealed class FeeRule
{
    public int Id { get; set; }
    public PlatformCode Platform { get; set; }
    public string? ListingType { get; set; }               // classico | premium | null (qualquer)
    public decimal CommissionPct { get; set; }             // 0.12, 0.17, 0.20
    public decimal FixedFeeBrl { get; set; }               // Shopee 4.00; ML custo fixo por faixa
    public decimal? PriceMinBrl { get; set; }              // faixa de preço em que a regra vale
    public decimal? PriceMaxBrl { get; set; }
    public decimal? FeeCapBrl { get; set; }                // Shopee: teto de comissão (100)
    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
    public string? Notes { get; set; }
}
```
Configurações: `HasConversion<string>()` para enums; índice `(code, valid_from)` e `(platform, listing_type, valid_from)`; check `valid_to IS NULL OR valid_to >= valid_from`.

**Seed (em `migrationBuilder.InsertData`, `valid_from = 2024-08-01`; valores a confirmar periodicamente — são os praticados em 2025/2026):**

| Tabela | Linha | Valores |
|---|---|---|
| tax_rule | `II_LOW` | rate 0.20, ThresholdMaxUsd 50, Outside, "Remessa Conforme ≤ US$50 (Lei 14.902/2024)" |
| tax_rule | `II_HIGH` | rate 0.60, ThresholdMinUsd 50, DeductionUsd 20, Outside, "> US$50 com dedução de US$20" |
| tax_rule | `ICMS` | rate 0.17, Inside, Uf null, "alíquota uniforme Convênio ICMS 81/2023; por dentro" |
| fee_rule | ML clássico | 0.12, fixed 0, PriceMin 79, cap null |
| fee_rule | ML clássico < 79 | 0.12, fixed 6.75, PriceMin 50, PriceMax 78.99 |
| fee_rule | ML clássico 29–50 | 0.12, fixed 6.50, PriceMin 29, PriceMax 49.99 |
| fee_rule | ML clássico < 29 | 0.12, fixed 6.25, PriceMax 28.99 |
| fee_rule | ML premium (4 faixas) | 0.17 com os mesmos custos fixos acima |
| fee_rule | Shopee | 0.20, fixed 4.00, FeeCap 100, ListingType null |

> Observação: a comissão ML varia por categoria (11–14% clássico, 16–19% premium). A fase 2 usa 12%/17% como default da categoria "Celulares e Telefones › Acessórios"; a coluna `CategoryGroup` pode ser adicionada depois sem quebrar o calculator.

### 2. Carregador de regras vigentes

`src/ChinaMarket.Core/Pricing/RuleSetProvider.cs`
```csharp
public sealed record RuleSet(IReadOnlyList<TaxRule> Taxes, IReadOnlyList<FeeRule> Fees, DateOnly AsOf);

public sealed class RuleSetProvider(IDbContextFactory<AppDbContext> factory, IMemoryCache cache)
{
    public async Task<RuleSet> GetAsync(DateOnly asOf, CancellationToken ct) =>
        (await cache.GetOrCreateAsync($"rules:{asOf:yyyyMMdd}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            await using var db = await factory.CreateDbContextAsync(ct);
            var taxes = await db.TaxRules.AsNoTracking().Where(r => r.ValidFrom <= asOf && (r.ValidTo == null || r.ValidTo >= asOf)).ToListAsync(ct);
            var fees  = await db.FeeRules.AsNoTracking().Where(r => r.ValidFrom <= asOf && (r.ValidTo == null || r.ValidTo >= asOf)).ToListAsync(ct);
            return new RuleSet(taxes, fees, asOf);
        }))!;
}
```

### 3. Câmbio

`src/ChinaMarket.Core/Fx/IFxRateSource.cs` e implementações em `src/ChinaMarket.Core/Fx/`:
```csharp
public interface IFxRateSource { string Name { get; } Task<decimal?> GetAsync(string pair, CancellationToken ct); } // pair: "USDBRL"

public sealed class AwesomeApiFxSource(HttpClient http) : IFxRateSource   // https://economia.awesomeapi.com.br/json/last/USD-BRL,CNY-BRL
{
    public string Name => "awesomeapi";
    public async Task<decimal?> GetAsync(string pair, CancellationToken ct)
    {
        var code = $"{pair[..3]}-{pair[3..]}";
        using var doc = await http.GetFromJsonAsync<JsonDocument>($"json/last/{code}", ct);
        return doc?.RootElement.TryGetProperty(pair, out var e) == true && decimal.TryParse(e.GetProperty("bid").GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}

public sealed class BcbPtaxFxSource(HttpClient http, TimeProvider clock) : IFxRateSource
{   // https://olinda.bcb.gov.br/olinda/servico/PTAX/versao/v1/odata/CotacaoMoedaDia(moeda=@moeda,dataCotacao=@dataCotacao)?@moeda='USD'&@dataCotacao='08-20-2026'&$format=json
    public string Name => "bcb-ptax";
    public async Task<decimal?> GetAsync(string pair, CancellationToken ct) { /* cotacaoVenda do último dia útil; para CNY a PTAX existe ("CNY") */ }
}

public sealed class CompositeFxRateProvider(IEnumerable<IFxRateSource> sources, IConnectionMultiplexer redis,
    IDbContextFactory<AppDbContext> factory, TimeProvider clock, ILogger<CompositeFxRateProvider> log) : IFxRateProvider
{
    public async Task<FxQuote> GetAsync(string currency, CancellationToken ct)   // "USD" | "CNY" | "BRL"
    {
        if (currency == "BRL") return new("BRLBRL", 1m, "identity", clock.GetUtcNow());
        var pair = $"{currency}BRL"; var db = redis.GetDatabase();
        if (await db.StringGetAsync($"fx:{pair}") is { HasValue: true } cached) return JsonSerializer.Deserialize<FxQuote>(cached!)!;

        foreach (var src in sources)                                               // ordem de registro = prioridade
        {
            try
            {
                if (await src.GetAsync(pair, ct) is { } rate and > 0)
                {
                    var q = new FxQuote(pair, rate, src.Name, clock.GetUtcNow());
                    await db.StringSetAsync($"fx:{pair}", JsonSerializer.Serialize(q), TimeSpan.FromMinutes(15));
                    await PersistAsync(q, ct);
                    return q;
                }
            }
            catch (Exception ex) { log.LogWarning(ex, "fonte {Src} falhou para {Pair}", src.Name, pair); }
        }
        // último recurso: última taxa persistida (até 24 h), com flag Stale
        await using var ctx = await factory.CreateDbContextAsync(ct);
        var last = await ctx.FxRates.AsNoTracking().Where(f => f.Pair == pair).OrderByDescending(f => f.CapturedAt).FirstOrDefaultAsync(ct)
                   ?? throw new FxUnavailableException(pair);
        if (clock.GetUtcNow() - last.CapturedAt > TimeSpan.FromHours(24)) throw new FxUnavailableException(pair, "taxa > 24 h");
        return new(pair, last.Rate, last.Source + "(stale)", last.CapturedAt, Stale: true);
    }
}
public sealed record FxQuote(string Pair, decimal Rate, string Source, DateTimeOffset CapturedAt, bool Stale = false);
```
Registro: `AddHttpClient<AwesomeApiFxSource>(c => c.BaseAddress = new("https://economia.awesomeapi.com.br/")).AddStandardResilienceHandler()`; idem BCB; `AddSingleton<IFxRateSource>` na ordem AwesomeAPI → BCB. Job Hangfire `fx-refresh` (`*/15 * * * *`) chama `GetAsync("USD")` e `GetAsync("CNY")` após `KeyDelete` do cache para forçar captura e histórico contínuo.

### 4. MarginCalculator (puro)

`src/ChinaMarket.Core/Pricing/MarginCalculator.cs`
```csharp
public sealed record MarginInput(
    decimal PriceOrig, string Currency, decimal FxRateToBrl, decimal UsdBrlRate,
    decimal ShippingEstimateBrl, int Qty,                     // frete total do lote / qty → por unidade
    decimal SellPriceBrl, PlatformCode Marketplace, string? ListingType,
    decimal OutboundShippingBrl,                              // frete de saída pago pelo vendedor (0 se comprador paga)
    int SoldLast30d, decimal SellerScore,                     // para opportunity_score (seller 0..1)
    string? Uf = null);

public sealed record MarginResult(
    decimal CostUnitBrl, decimal ShippingUnitBrl, decimal ImportTaxBrl, decimal IcmsBrl, decimal LandedCostBrl,
    decimal MarketplaceFeeBrl, decimal NetMarginBrl, decimal MarginPct, decimal DemandScore, decimal OpportunityScore,
    string AppliedIiRule, int AppliedFeeRuleId);

public sealed class MarginCalculator
{
    public MarginResult Calculate(MarginInput i, RuleSet rules)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(i.Qty, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(i.FxRateToBrl, 0);

        var cost     = R(i.PriceOrig * i.FxRateToBrl);
        var shipUnit = R(i.ShippingEstimateBrl / i.Qty);
        var cif      = cost + shipUnit;
        var cifUsd   = cif / i.UsdBrlRate;

        var ii = rules.Taxes.Where(t => t.Code.StartsWith("II_") && (t.ThresholdMaxUsd is null || cifUsd <= t.ThresholdMaxUsd)
                                                                 && (t.ThresholdMinUsd is null || cifUsd >  t.ThresholdMinUsd))
                             .OrderBy(t => t.ThresholdMaxUsd ?? decimal.MaxValue).FirstOrDefault()
                 ?? throw new RuleNotFoundException($"II para CIF US$ {cifUsd:F2}");
        var iiBrl = R(Math.Max(cif * ii.Rate - ii.DeductionUsd * i.UsdBrlRate, 0m));

        var icms = rules.Taxes.FirstOrDefault(t => t.Code == "ICMS" && t.Uf == i.Uf) ?? rules.Taxes.First(t => t.Code == "ICMS" && t.Uf == null);
        var icmsBase = cif + iiBrl;
        var icmsBrl = R(icms.BaseMode == TaxBaseMode.Inside ? icmsBase / (1 - icms.Rate) * icms.Rate : icmsBase * icms.Rate);

        var landed = cif + iiBrl + icmsBrl;

        var fee = rules.Fees.Where(f => f.Platform == i.Marketplace && (f.ListingType is null || f.ListingType == i.ListingType)
                                    && (f.PriceMinBrl is null || i.SellPriceBrl >= f.PriceMinBrl) && (f.PriceMaxBrl is null || i.SellPriceBrl <= f.PriceMaxBrl))
                           .OrderByDescending(f => f.ListingType is not null).FirstOrDefault()
               ?? throw new RuleNotFoundException($"fee {i.Marketplace}/{i.ListingType} @ {i.SellPriceBrl}");
        var commission = R(i.SellPriceBrl * fee.CommissionPct);
        if (fee.FeeCapBrl is { } cap && commission > cap) commission = cap;
        var feeBrl = commission + fee.FixedFeeBrl;

        var net = R(i.SellPriceBrl - landed - feeBrl - i.OutboundShippingBrl);
        var pct = landed == 0 ? 0 : Math.Round(net / landed, 4);

        var demand = OpportunityScoreCalculator.NormDemand(i.SoldLast30d);
        var opp = OpportunityScoreCalculator.Compute(pct, demand, i.SellerScore);
        return new(cost, shipUnit, iiBrl, icmsBrl, landed, feeBrl, net, pct, demand, opp, ii.Code, fee.Id);
    }
    private static decimal R(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
}

public static class OpportunityScoreCalculator
{
    public const int DemandSaturation = 1000;                                   // 1000 vendas/30d = demanda máxima
    public static decimal NormDemand(int sold30) => sold30 <= 0 ? 0 : Math.Min((decimal)(Math.Log10(sold30 + 1) / Math.Log10(DemandSaturation + 1)), 1m);
    public static decimal NormMargin(decimal pct) => Math.Clamp(pct, 0m, 1m);     // 100% de margem = 1
    public static decimal Compute(decimal marginPct, decimal demandNorm, decimal sellerScore) =>
        Math.Round(0.45m * NormMargin(marginPct) + 0.35m * Math.Clamp(demandNorm, 0, 1) + 0.20m * Math.Clamp(sellerScore, 0, 1), 4);
}
```

### 5. Exemplos numéricos (calculados à mão — base dos testes)

Premissas comuns: CNYBRL = 0.78, USDBRL = 5.40, regras do seed.

**A — Fone TWS, Rakumart, ML clássico ≥ R$79**
- `PriceOrig` 35 CNY → custo 35 × 0.78 = **27.30**; frete lote 120.00 / qty 10 = **12.00**; CIF = 39.30 (= US$ 7.28 → `II_LOW`)
- II = 39.30 × 0.20 = **7.86**; ICMS por dentro: (39.30 + 7.86) / 0.83 × 0.17 = 47.16 / 0.83 = 56.8193 × 0.17 = **9.66**
- landed = 39.30 + 7.86 + 9.66 = **56.82**
- venda 129.90 clássico: comissão 12% = **15.59**, custo fixo 0 (≥ 79); frete saída 22.00
- net = 129.90 − 56.82 − 15.59 − 22.00 = **35.49**; margem = 35.49 / 56.82 = **0.6246** (62,46%)
- sold30 = 120 → demand = log10(121)/log10(1001) = 2.0828/3.0004 = **0.6942**; seller 0.65
- opp = 0.45×0.6246 + 0.35×0.6942 + 0.20×0.65 = 0.2811 + 0.2430 + 0.1300 = **0.6541**

**B — mesmo produto na Shopee a R$59.90** (landed 56.82): comissão 20% = 11.98 + 4.00 = **15.98**; saída 0 → net = 59.90 − 56.82 − 15.98 = **−12.90**; margem **−0.2270**; opp = 0 + 0.35×0.6942 + 0.13 = **0.3730** (margem negativa não pontua).

**C — mesmo produto ML premium a R$69.90** (< 79): comissão 17% = 11.88 + fixo 6.75 = **18.63**; net = 69.90 − 56.82 − 18.63 = **−5.55**; margem **−0.0977**.

**D — Drone AliExpress US$60, acima da faixa** : custo 60 × 5.40 = **324.00**; frete 30.00/1 = 30.00; CIF 354.00 = US$ 65.56 → `II_HIGH`: 354.00 × 0.60 − 20 × 5.40 = 212.40 − 108.00 = **104.40**; ICMS = (354.00 + 104.40)/0.83 × 0.17 = 458.40/0.83 = 552.2892 × 0.17 = **93.89**; landed = **552.29**; venda 999.00 clássico 12% = **119.88**; saída 30.00 → net = 999.00 − 552.29 − 119.88 − 30.00 = **296.83**; margem **0.5374**.

**E — Shopee com teto**: venda 700.00 → 20% = 140.00 → cap **100.00** + 4.00 = **104.00**.

## Critérios de aceite

- **Given** exemplos A–E **When** `Calculate` **Then** cada campo bate com os números acima (tolerância 0.01 em BRL; 0.0001 em pct/score).
- **Given** CIF exatamente US$50.00 **Then** aplica `II_LOW` (≤ 50); US$50.01 → `II_HIGH`.
- **Given** `II_HIGH` com CIF pequeno de modo que 60% < dedução **Then** II = 0 (não negativo).
- **Given** `Uf="SC"` sem regra específica **Then** usa ICMS nacional; com regra `ICMS/SC` vigente **Then** usa a específica.
- **Given** regra com `ValidTo` anterior a `AsOf` **Then** `RuleSetProvider` não a retorna; ausência total → `RuleNotFoundException`.
- **Given** AwesomeAPI fora **When** `GetAsync("CNY")` **Then** usa BCB e `Source="bcb-ptax"`; ambos fora e `fx_rate` com < 24 h → `Stale=true`; > 24 h → `FxUnavailableException`.
- **Given** `Qty=0` ou `FxRateToBrl<=0` **Then** `ArgumentOutOfRangeException`.

## Testes

`tests/ChinaMarket.UnitTests/Pricing/MarginCalculatorTests.cs` — `RuleSet` construído em memória a partir de `SeedRules.Default()` (classe compartilhada com a migration):
```csharp
[Fact] public void ExampleA_MlClassico_TwsEarbuds()
{
    var r = _calc.Calculate(new(35m, "CNY", 0.78m, 5.40m, 120m, 10, 129.90m, PlatformCode.MercadoLivre, "classico", 22m, 120, 0.65m), _rules);
    r.CostUnitBrl.Should().Be(27.30m); r.ShippingUnitBrl.Should().Be(12.00m);
    r.ImportTaxBrl.Should().Be(7.86m);  r.IcmsBrl.Should().Be(9.66m);  r.LandedCostBrl.Should().Be(56.82m);
    r.MarketplaceFeeBrl.Should().Be(15.59m); r.NetMarginBrl.Should().Be(35.49m);
    r.MarginPct.Should().BeApproximately(0.6246m, 0.0001m); r.OpportunityScore.Should().BeApproximately(0.6541m, 0.0002m);
    r.AppliedIiRule.Should().Be("II_LOW");
}
[Fact] public void ExampleB_Shopee_NegativeMargin() { /* net −12.90, pct −0.2270, opp 0.3730 */ }
[Fact] public void ExampleC_MlPremiumUnder79_FixedFee() { /* fee 18.63, net −5.55 */ }
[Fact] public void ExampleD_AliExpress_IiHighWithDeduction() { /* II 104.40, ICMS 93.89, landed 552.29, net 296.83 */ }
[Fact] public void ExampleE_ShopeeFeeCap() { /* fee 104.00 */ }
[Theory, InlineData(50.00, "II_LOW"), InlineData(50.01, "II_HIGH")] public void Threshold_Boundary(...) ...
[Fact] public void IiHigh_NeverNegative() ...
[Fact] public void Icms_UfSpecificOverridesNational() ...
```
`OpportunityScoreCalculatorTests`: `NormDemand(0)=0`, `NormDemand(1000)=1`, `NormDemand(10^6)=1`, `NormMargin(-0.5)=0`, `NormMargin(2.5)=1`.
`CompositeFxRateProviderTests` (MockHttp + Testcontainers Redis/Postgres, `Category=Integration`): `UsesPrimary`, `FallsBackToBcb`, `ReturnsStaleFromDb`, `ThrowsWhenTooOld`, `CachesFor15Min`.
`RuleSetProviderTests` (Testcontainers PostgreSQL): `FiltersByValidity`.

## Definition of Done

- [ ] Entidades `TaxRule`/`FeeRule`, configurações, migration `AddTaxAndFeeRules` com seed via `SeedRules.Default()` (mesma fonte usada nos testes).
- [ ] `IFxRateSource` ×2, `CompositeFxRateProvider` registrado como `IFxRateProvider` (substitui a base do 00-07), job `fx-refresh` a cada 15 min gravando `fx_rate`.
- [ ] `MarginCalculator`, records e `OpportunityScoreCalculator` puros em `src/ChinaMarket.Core/Pricing/`; registrados como `Singleton`.
- [ ] Testes A–E e de borda verdes; números documentados no XML doc da classe de teste.
- [ ] `dotnet ef migrations script --idempotent` gera SQL sem erro; `dotnet test tests/ChinaMarket.UnitTests` verde.
- [ ] Nenhuma alíquota/comissão literal fora de `SeedRules`/banco (`grep -rn "0\.17m\|0\.60m" src/ChinaMarket.Core --include=*.cs` retorna só `SeedRules.cs`).

## Riscos e observações

- Legislação: Remessa Conforme (20% ≤ US$50; 60% − US$20 acima) e ICMS 17% podem mudar — por isso `valid_from/valid_to`; um novo valor é **nova linha**, nunca update (a tela do 02-07 encerra a linha antiga com `valid_to = ontem`).
- O imposto incide sobre a **remessa** (lote), não por unidade; o cálculo unitário é uma aproximação proporcional válida quando todas as unidades vão na mesma remessa. Para Rakumart (consolidado por kg) o `ShippingEstimateBrl` já é do lote.
- Comissão ML por categoria: default 12%/17%; ajustar via `fee_rule` por categoria numa fase posterior (coluna `category_group`).
- Frete de saída: ML obriga frete grátis ≥ R$79 (custo ≈ R$20–45 por faixa de peso/reputação); usar `OutboundShippingBrl` informado pelo chamador (02-07 usa valor padrão configurável `Pricing:DefaultOutboundShippingBrl = 22`).
- AwesomeAPI entrega cotação comercial, não a de cartão/remessa; aplicar spread configurável `Pricing:FxSpreadPct` (default 4%) no 02-07 ao montar `FxRateToBrl`.

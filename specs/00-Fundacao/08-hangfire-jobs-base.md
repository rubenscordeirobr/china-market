# 08 — Jobs recorrentes base do Hangfire: câmbio (FxRateRefreshJob) e disparo de scrapes

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | dotnet-core-data |
| Depende de | 00-03, 00-04, 00-06 |
| Estimativa | 1d |
| Status | done |

## Objetivo

Registrar os jobs recorrentes do Hangfire previstos na arquitetura: `FxRateRefreshJob` (a cada 15 min, consulta a AwesomeAPI para USD-BRL e CNY-BRL, grava em `fx_rate` e atualiza cache Redis), `SupplierScrapeJob` (a cada 6 h) e `MarketplaceScrapeJob` (a cada 12 h) que leem `scrape_job` habilitados e publicam `ScrapeRequested`; e entregar `IFxRateProvider` com cache Redis (TTL 15 min) e fallback ao banco, pronto para o `MarginCalculator` (fase 02) e o `OrderService` (fase 05).

## Contexto (trechos da arquitetura relevantes)

- §1.1 Scheduler: "Hangfire (servidor e dashboard dentro do app Blazor) — agenda varreduras (fornecedores a cada 6h, marketplaces a cada 12h, câmbio a cada 15 min)".
- §1 diagrama: `SCHED -->|publica ScrapeRequested| MQ`; `MARGIN --> FX` (AwesomeAPI / Open Exchange Rates); `MARGIN --> REDIS` (cache · câmbio).
- §2.3: "custo_unit_brl = preço_orig × fx_rate(moeda→BRL) [Redis, TTL 15 min]". §2.1: `FX_RATE { pair "USDBRL|CNYBRL", rate, source, captured_at }`.
- §1.3: `OrderService(..., IFxRateProvider fx)` → `fx.GetAsync(opp.Match.SupplierProduct.Currency, ct)`; §4.3: "Trava de câmbio: `fx_rate_locked` registrado no pedido".
- §2.1: `SCRAPE_JOB { job_type, platform_id, category_id, cron, params, enabled }`.

## Escopo — dentro / fora

**Dentro**
- `src/ChinaMarket.Core/Fx/{IFxRateProvider,FxRateProvider,AwesomeApiClient,FxOptions}.cs`.
- `src/ChinaMarket.Web/Jobs/{FxRateRefreshJob,SupplierScrapeJob,MarketplaceScrapeJob,HangfireJobsRegistrar}.cs`.
- Seed de 4 linhas em `scrape_job` (migration `SeedScrapeJobs`).
- Tela de Operações: lista de jobs recorrentes com botão "Executar agora" (`RecurringJob.TriggerJob`).

**Fora**
- `MarginCalculator` (fase 02); consumo real de `ScrapeRequested` (fases 01/02); `RakumartQuoteWatcher` e smoke test de DOM (fases 05/06).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Opções — `src/ChinaMarket.Core/Fx/FxOptions.cs`

```csharp
namespace ChinaMarket.Core.Fx;

public sealed class FxOptions
{
    public const string Section = "Fx";
    public string AwesomeApiBaseUrl { get; init; } = "https://economia.awesomeapi.com.br";
    public string? AwesomeApiToken { get; init; }                    // opcional; sem token há rate limit público
    public TimeSpan CacheTtl { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan MaxStaleness { get; init; } = TimeSpan.FromHours(6); // acima disso, GetAsync lança
    public string RefreshCron { get; init; } = "*/15 * * * *";
}
```

### 2. Cliente da AwesomeAPI — `Fx/AwesomeApiClient.cs`

Endpoint: `GET /json/last/USD-BRL,CNY-BRL` → `{ "USDBRL": { "bid": "5.4321", "create_date": "2026-08-20 10:15:03", ... }, "CNYBRL": {...} }`.

```csharp
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChinaMarket.Core.Enums;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Core.Fx;

public sealed record FxQuote(FxPair Pair, decimal Rate, DateTimeOffset QuotedAt, string Source);

public interface IFxQuoteSource
{
    Task<IReadOnlyList<FxQuote>> GetLatestAsync(CancellationToken ct);
}

public sealed class AwesomeApiClient(HttpClient http, IOptions<FxOptions> options) : IFxQuoteSource
{
    private static readonly TimeZoneInfo Brt = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public async Task<IReadOnlyList<FxQuote>> GetLatestAsync(CancellationToken ct)
    {
        var url = "/json/last/USD-BRL,CNY-BRL";
        if (!string.IsNullOrEmpty(options.Value.AwesomeApiToken)) url += $"?token={options.Value.AwesomeApiToken}";

        var payload = await http.GetFromJsonAsync<Dictionary<string, AwesomeQuote>>(url, ct)
                      ?? throw new InvalidOperationException("AwesomeAPI retornou corpo vazio");

        var result = new List<FxQuote>(2);
        foreach (var (key, q) in payload)
        {
            if (!Enum.TryParse<FxPair>(key, ignoreCase: true, out var pair)) continue;
            var rate = decimal.Parse(q.Bid, NumberStyles.Number, CultureInfo.InvariantCulture);
            var local = DateTime.ParseExact(q.CreateDate, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
            var quotedAt = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Brt.GetUtcOffset(local));
            result.Add(new FxQuote(pair, rate, quotedAt, "awesomeapi"));
        }
        if (result.Count == 0) throw new InvalidOperationException("AwesomeAPI não retornou USDBRL/CNYBRL");
        return result;
    }

    private sealed record AwesomeQuote(
        [property: JsonPropertyName("bid")] string Bid,
        [property: JsonPropertyName("create_date")] string CreateDate);
}
```

Registro (Core, `Fx/FxExtensions.cs`):
```csharp
public static IServiceCollection AddChinaMarketFx(this IServiceCollection services, IConfiguration cfg)
{
    services.Configure<FxOptions>(cfg.GetSection(FxOptions.Section));
    services.AddHttpClient<IFxQuoteSource, AwesomeApiClient>((sp, c) =>
    {
        c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<FxOptions>>().Value.AwesomeApiBaseUrl);
        c.Timeout = TimeSpan.FromSeconds(10);
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ChinaMarket/1.0");
    })
    .AddStandardResilienceHandler(o =>
    {
        o.Retry.MaxRetryAttempts = 3;
        o.Retry.Delay = TimeSpan.FromSeconds(1);
        o.CircuitBreaker.FailureRatio = 0.5;
        o.CircuitBreaker.SamplingDuration = TimeSpan.FromMinutes(2);
    });
    services.AddSingleton<IFxRateProvider, FxRateProvider>();
    return services;
}
```

### 3. `IFxRateProvider` com cache Redis — `Fx/FxRateProvider.cs`

```csharp
using System.Globalization;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ChinaMarket.Core.Fx;

public sealed record FxRateSnapshot(FxPair Pair, decimal Rate, DateTimeOffset CapturedAt, string Source);

public interface IFxRateProvider
{
    /// <summary>Taxa moeda→BRL. BRL retorna 1. Lança <see cref="FxRateUnavailableException"/> se não houver cotação fresca.</summary>
    Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default);
    Task SetAsync(FxRateSnapshot snapshot, CancellationToken ct = default);
}

public sealed class FxRateUnavailableException(string message) : Exception(message);

public sealed class FxRateProvider(
    IConnectionMultiplexer redis,
    IDbContextFactory<AppDbContext> factory,
    IOptions<FxOptions> options,
    ILogger<FxRateProvider> log) : IFxRateProvider
{
    private static string Key(FxPair pair) => $"fx:{pair}";

    public async Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default)
    {
        if (currency == Currency.BRL)
            return new(FxPair.USDBRL, 1m, DateTimeOffset.UtcNow, "identity"); // Pair irrelevante para BRL

        var pair = ToPair(currency);
        var db = redis.GetDatabase();
        var cached = await db.StringGetAsync(Key(pair));
        if (cached.HasValue && TryParse(pair, cached!, out var snap)) return snap;

        // Fallback: última linha do banco
        await using var ctx = await factory.CreateDbContextAsync(ct);
        var last = await ctx.FxRates.AsNoTracking()
            .Where(f => f.Pair == pair)
            .OrderByDescending(f => f.CapturedAt)
            .Select(f => new FxRateSnapshot(f.Pair, f.Rate, f.CapturedAt, f.Source))
            .FirstOrDefaultAsync(ct);

        if (last is null || DateTimeOffset.UtcNow - last.CapturedAt > options.Value.MaxStaleness)
            throw new FxRateUnavailableException($"Sem cotação fresca para {pair} (última: {last?.CapturedAt:u})");

        log.LogWarning("Cache Redis vazio para {Pair}; usando banco ({CapturedAt:u})", pair, last.CapturedAt);
        await SetAsync(last, ct);
        return last;
    }

    public async Task SetAsync(FxRateSnapshot s, CancellationToken ct = default)
    {
        var value = string.Join('|', s.Rate.ToString(CultureInfo.InvariantCulture), s.CapturedAt.ToUnixTimeSeconds(), s.Source);
        await redis.GetDatabase().StringSetAsync(Key(s.Pair), value, options.Value.CacheTtl);
    }

    private static FxPair ToPair(Currency c) => c switch
    {
        Currency.USD => FxPair.USDBRL,
        Currency.CNY => FxPair.CNYBRL,
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "Moeda sem par cambial"),
    };

    private static bool TryParse(FxPair pair, string raw, out FxRateSnapshot snap)
    {
        snap = default!;
        var parts = raw.Split('|');
        if (parts.Length != 3) return false;
        if (!decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)) return false;
        if (!long.TryParse(parts[1], out var unix)) return false;
        snap = new(pair, rate, DateTimeOffset.FromUnixTimeSeconds(unix), parts[2]);
        return true;
    }
}
```

### 4. `FxRateRefreshJob` — `src/ChinaMarket.Web/Jobs/FxRateRefreshJob.cs`

```csharp
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Fx;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

public sealed class FxRateRefreshJob(
    IFxQuoteSource source,
    IFxRateProvider provider,
    IDbContextFactory<AppDbContext> factory,
    ILogger<FxRateRefreshJob> log)
{
    public const string JobId = "fx-rate-refresh";

    [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120])]
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    [Queue("critical")]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var quotes = await source.GetLatestAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);

        foreach (var q in quotes)
        {
            // Evita duplicar quando a API ainda não atualizou a cotação
            var exists = await db.FxRates.AnyAsync(f => f.Pair == q.Pair && f.CapturedAt == q.QuotedAt, ct);
            if (!exists)
                db.FxRates.Add(new FxRate { Pair = q.Pair, Rate = q.Rate, Source = q.Source, CapturedAt = q.QuotedAt });

            await provider.SetAsync(new FxRateSnapshot(q.Pair, q.Rate, q.QuotedAt, q.Source), ct);
            log.LogInformation("FX {Pair} = {Rate} ({QuotedAt:u})", q.Pair, q.Rate, q.QuotedAt);
        }
        await db.SaveChangesAsync(ct);
    }
}
```

### 5. Jobs de scrape — `Jobs/SupplierScrapeJob.cs` (Marketplace é espelho com `PlatformRole.Marketplace`)

```csharp
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using Hangfire;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

public sealed class SupplierScrapeJob(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, ILogger<SupplierScrapeJob> log)
{
    public const string JobId = "scrape-suppliers";

    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public Task ExecuteAsync(CancellationToken ct) => ScrapeJobPublisher.PublishAsync(factory, bus, log, PlatformRole.Supplier, ct);
}

internal static class ScrapeJobPublisher
{
    public static async Task PublishAsync(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, ILogger log, PlatformRole role, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = await db.ScrapeJobs.AsNoTracking()
            .Include(j => j.Platform).Include(j => j.Category)
            .Where(j => j.Enabled && j.Platform.Role == role)
            .ToListAsync(ct);

        foreach (var j in jobs)
        {
            var msg = new ScrapeRequested(j.Id, j.Platform.Code, j.JobType, j.CategoryId,
                j.Category?.Keywords ?? [], Guid.NewGuid(), DateTimeOffset.UtcNow);
            await bus.Publish(msg, ct);
            log.LogInformation("ScrapeRequested publicado: job={JobId} {Platform}/{Category}", j.Id, j.Platform.Code, j.Category?.Name);
        }
        if (jobs.Count == 0) log.LogWarning("Nenhum scrape_job habilitado para {Role}", role);
    }
}
```

### 6. Registro dos recorrentes — `Jobs/HangfireJobsRegistrar.cs`

```csharp
using ChinaMarket.Core.Fx;
using Hangfire;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Jobs;

public sealed class HangfireJobsRegistrar(IRecurringJobManager jobs, IOptions<FxOptions> fx) : IHostedService
{
    public Task StartAsync(CancellationToken ct)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var opts = new RecurringJobOptions { TimeZone = tz };

        jobs.AddOrUpdate<FxRateRefreshJob>(FxRateRefreshJob.JobId, "critical", j => j.ExecuteAsync(CancellationToken.None), fx.Value.RefreshCron, opts);
        jobs.AddOrUpdate<SupplierScrapeJob>(SupplierScrapeJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "0 */6 * * *", opts);
        jobs.AddOrUpdate<MarketplaceScrapeJob>(MarketplaceScrapeJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "0 */12 * * *", opts);

        // Garante cotação logo na primeira subida
        jobs.Trigger(FxRateRefreshJob.JobId);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
```

`Program.cs`: `builder.Services.AddChinaMarketFx(cfg); builder.Services.AddScoped<FxRateRefreshJob>(); AddScoped<SupplierScrapeJob>(); AddScoped<MarketplaceScrapeJob>(); AddHostedService<HangfireJobsRegistrar>();`. O `CancellationToken.None` na expressão é substituído pelo Hangfire pelo token real do job (convenção do Hangfire 1.8).

### 7. Seed de `scrape_job` — migration `SeedScrapeJobs`

```csharp
migrationBuilder.InsertData("scrape_job",
    ["id", "job_type", "platform_id", "category_id", "cron", "params", "enabled"],
    new object[,]
    {
        { 1, "SupplierCatalog",   (short)1, 3, "0 */6 * * *",  "{\"maxPages\":5}",  true  },  // Rakumart / Fones TWS
        { 2, "SupplierCatalog",   (short)2, 3, "0 */6 * * *",  "{\"maxPages\":5}",  false },  // AliExpress (liga na fase 01)
        { 3, "MarketplaceSearch", (short)3, 3, "0 */12 * * *", "{\"topN\":30}",     false },  // Mercado Livre (fase 02)
        { 4, "MarketplaceSearch", (short)4, 3, "0 */12 * * *", "{\"topN\":30}",     false },  // Shopee (fase 02)
    });
migrationBuilder.Sql("SELECT setval(pg_get_serial_sequence('scrape_job','id'), 100);");
```
Colunas `params` são jsonb: usar `HasColumnType("jsonb")` já definido; o `InsertData` com string é aceito pelo Npgsql.

### 8. Tela de Operações (placeholder funcional)

`Components/Pages/Ops/Index.razor` ganha uma `MudSimpleTable` com os 3 `RecurringJobDto` (via `JobStorage.Current.GetConnection().GetRecurringJobs()`), colunas Id, Cron, Última execução, Próxima, e `MudIconButton` "Executar agora" → `IRecurringJobManager.Trigger(id)` + `Snackbar`. Somente `Policies.AdminOnly`. Também exibe um `MudChip` com a última cotação USD/CNY lida via `IFxRateProvider` (try/catch `FxRateUnavailableException` → chip vermelho "sem cotação").

## Critérios de aceite (Given/When/Then)

1. **Given** Web sobe com Hangfire, **When** `/hangfire/recurring`, **Then** lista `fx-rate-refresh` (`*/15 * * * *`, fila `critical`), `scrape-suppliers` (`0 */6 * * *`), `scrape-marketplaces` (`0 */12 * * *`) no fuso `America/Sao_Paulo`.
2. **Given** internet disponível, **When** `FxRateRefreshJob` roda, **Then** `fx_rate` recebe 2 linhas (USDBRL, CNYBRL) com `source='awesomeapi'` e Redis tem `fx:USDBRL`/`fx:CNYBRL` com TTL ≤ 900 s.
3. **Given** job roda 2 vezes sem a API mudar `create_date`, **When** consultado `fx_rate`, **Then** não há linhas duplicadas por `(pair, captured_at)`.
4. **Given** Redis vazio e `fx_rate` com linha de 1 h atrás, **When** `GetAsync(Currency.USD)`, **Then** retorna do banco e repovoa o cache (log de warning).
5. **Given** Redis vazio e `fx_rate` só com linha de 7 h atrás, **When** `GetAsync(Currency.CNY)`, **Then** lança `FxRateUnavailableException`.
6. **Given** `GetAsync(Currency.BRL)`, **Then** `Rate == 1` sem tocar Redis/banco.
7. **Given** `scrape_job` com `enabled=true` só para Rakumart, **When** `SupplierScrapeJob` executa, **Then** exatamente 1 `ScrapeRequested` publicado com `Platform=Rakumart`, `CategoryId=3` e `Keywords` do seed; o Worker.Supplier loga o recebimento.
8. **Given** AwesomeAPI fora (500), **When** job roda, **Then** 3 tentativas HTTP (resilience) + 2 retries Hangfire; job marcado `Failed` no dashboard; `GetAsync` continua servindo o cache.

## Testes

`tests/ChinaMarket.UnitTests/Fx/` (`[Trait("Category","Fx")]`):

- `AwesomeApiClientTests`: `HttpClient` com handler fake retornando JSON de exemplo → 2 `FxQuote` com `Rate=5.4321m` e `QuotedAt` em UTC-03:00; JSON sem pares → exceção.
- `FxRateProviderTests` (Testcontainers Redis + Postgres): cenários 4, 5, 6 acima; formato do valor em cache `"5.4321|1755690903|awesomeapi"`.
- `FxRateRefreshJobTests`: `IFxQuoteSource` substituído por NSubstitute; executa 2x; `db.FxRates.Count() == 2`; `provider.SetAsync` chamado 4x.
- `ScrapeJobPublisherTests`: `IPublishEndpoint` substituído; seed com 4 jobs (1 habilitado supplier) → `Publish` chamado 1x com `Platform=Rakumart`; role Marketplace → 0 chamadas + warning.

```csharp
[Fact]
public async Task Job_nao_duplica_cotacao_com_mesmo_create_date()
{
    var source = Substitute.For<IFxQuoteSource>();
    var at = new DateTimeOffset(2026, 8, 20, 10, 15, 3, TimeSpan.FromHours(-3));
    source.GetLatestAsync(Arg.Any<CancellationToken>()).Returns([
        new FxQuote(FxPair.USDBRL, 5.4321m, at, "awesomeapi"),
        new FxQuote(FxPair.CNYBRL, 0.7512m, at, "awesomeapi")]);
    var provider = Substitute.For<IFxRateProvider>();
    var job = new FxRateRefreshJob(source, provider, factory, NullLogger<FxRateRefreshJob>.Instance);

    await job.ExecuteAsync(default);
    await job.ExecuteAsync(default);

    await using var db = await factory.CreateDbContextAsync();
    (await db.FxRates.CountAsync()).Should().Be(2);
    await provider.Received(4).SetAsync(Arg.Any<FxRateSnapshot>(), Arg.Any<CancellationToken>());
}
```

## Definition of Done (checklist)

- [ ] `FxOptions`, `IFxQuoteSource`/`AwesomeApiClient` com `HttpClient` tipado + resilience handler
- [ ] `IFxRateProvider`/`FxRateProvider` com cache Redis (TTL 15 min), fallback banco, `MaxStaleness`, BRL = 1
- [ ] `FxRateRefreshJob`, `SupplierScrapeJob`, `MarketplaceScrapeJob` em `ChinaMarket.Web/Jobs`, registrados via `HangfireJobsRegistrar` com fuso `America/Sao_Paulo`
- [ ] Migration `SeedScrapeJobs` com 4 jobs (1 habilitado)
- [ ] Tela `/operacoes` lista recorrentes, permite "Executar agora" e mostra cotação atual
- [ ] `appsettings.json` com seção `Fx` (sem token); token via user-secrets/env `Fx__AwesomeApiToken`
- [ ] Testes `Category=Fx` verdes; dashboard Hangfire mostra as 3 execuções bem-sucedidas em dev

## Riscos e observações

- **AwesomeAPI**: gratuita, sem SLA; `bid` é cotação comercial, não a usada pelo cartão/PTAX. Na fase 02, `MarginCalculator` deve aplicar spread configurável (`FxOptions.SpreadPct`, ex.: +4%) sobre `Rate` antes de calcular custo; aqui gravamos a cotação crua.
- **CNY-BRL** na AwesomeAPI é cruzada via USD; se o par faltar, calcular `CNYBRL = USDBRL / USDCNY` como fallback (`/json/last/USD-BRL,USD-CNY`) — deixar TODO documentado em `AwesomeApiClient`.
- **Hangfire + `CancellationToken`**: o token só é cancelado no shutdown do servidor; jobs longos (scrape) devem também respeitar `DisableConcurrentExecution` para não empilhar quando o anterior atrasa.
- **Fuso horário**: cron avaliado em `America/Sao_Paulo` (horário de verão não existe mais no BR, mas manter `TimeZoneInfo` evita surpresa se voltar). Container precisa de `tzdata` (00-02 já instala).
- **`jobs.Trigger` no startup**: em múltiplas réplicas dispararia N vezes — aceitável (1 réplica, §7) e idempotente por `(pair, captured_at)`.

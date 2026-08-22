# 01-05 — Worker.Supplier: pipeline de coleta (consumer, scrape_run, progresso, idempotência, limites)

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | playwright-scraper |
| Depende de | 00-03 (`ScrapeJob`, `ScrapeRun`, `Category`), 00-06 (`ScrapeRequested`, `ScrapeRunUpdated`, `MassTransitExtensions.ConfigureScrapeSupplierQueue`, `IProgressPublisher`, `ProgressChannels.Scrapes`), 00-08 (`ScrapeJobPublisher`/`SupplierScrapeJob`), 01-01 (`ScrapeContext`, `DomainCircuitState`), 01-02 (`ISessionManager`), 01-03 (`IRakumartScraper`, `SupplierUpsertService`), 01-04 (`IAliExpressScraper`) |
| Estimativa | 3d |
| Status | done |

## Objetivo

Transformar o consumer placeholder de 00-06 no pipeline real do `ChinaMarket.Worker.Supplier`: consumir `ScrapeRequested` da fila `scrape.supplier` com `PrefetchCount=1`; garantir idempotência via `scrape_run` (criado pelo publicador, assumido pelo worker com `UPDATE … WHERE status='Pending'`); orquestrar categoria → keywords → `IScraper` correto (Rakumart/AliExpress) → `SupplierUpsertService`; manter contadores (`items_found`, `items_failed`, `blocks_detected`) e status (`Running`/`Succeeded`/`Failed`/`Blocked`); publicar `ScrapeRunUpdated` via Redis Pub/Sub a cada N itens e ao final; respeitar cancelamento gracioso (SIGTERM) e **limites diários por plataforma**; e ligar o roteamento supplier × marketplace por tipo de mensagem.

## Contexto (trechos da arquitetura relevantes)

- §1 diagrama: `SCHED -->|publica ScrapeRequested| MQ`; `MQ --> W1`; `W1 -->|mesmo AppDbContext| PG`; eventos de progresso via Redis Pub/Sub → `BackgroundService` no Web → `ScrapeHub`.
- §1.1 Fila: "Desacopla o app Web dos workers; permite retry, DLQ, priorização". §7: "cada worker consome 1 fila; escalar horizontalmente por réplica".
- §2.1: `SCRAPE_JOB { job_type, platform_id, category_id, cron, params, enabled }`, `SCRAPE_RUN { scrape_job_id, status, items_found, items_failed, blocks_detected, started_at, finished_at, error }`.
- §5.1 C3: "Horários plausíveis, volume diário limitado por conta". §5.3: "Circuit breaker por domínio: 5 bloqueios em 10 min → pausa 30 min".
- §6 tabela: `ScrapeHub` → `ScrapeRunUpdated(runId, itemsFound, blocks)`; `ScrapeOpsService.RunJobNowAsync(jobId)`, `GetRecentRunsAsync()`.
- 00-06: consumer `ScrapeRequestedConsumer` + `ScrapeRequestedConsumerDefinition` (`EndpointName = Queues.ScrapeSupplier`, `ConfigureScrapeSupplierQueue` com `PrefetchCount=1`, quorum, TTL 12 h); "Alternativa definitiva (fase 01): tipos distintos `SupplierScrapeRequested`/`MarketplaceScrapeRequested` herdando de `IScrapeRequested`".
- 00-08: `ScrapeJobPublisher.PublishAsync` publica `ScrapeRequested(j.Id, j.Platform.Code, j.JobType, j.CategoryId, keywords, corr, now)`; `params` jsonb `{"maxPages":5}`.
- 02-04 (Benchmark) espera reutilizar daqui: `ScrapeRunTracker.TryStartAsync(runId)`, `ScrapeRequested.ScrapeRunId`, padrão de consumer/upsert.

## Escopo — dentro / fora

**Dentro**
- Contrato: `ScrapeRequested` ganha `long ScrapeRunId` e `ScrapeKind Kind` (aditivo; `IScrapeRequested` marker). `ScrapeJobPublisher` (00-08) passa a **criar o `scrape_run` (`Pending`) antes de publicar**.
- `ChinaMarket.Scraping.Core/Runs/{ScrapeRunTracker,ScrapeProgressReporter,DailyQuota}` (compartilhados com 02-04).
- `Worker.Supplier/Consumers/SupplierScrapeConsumer.cs` (+ `Definition`), `Pipeline/SupplierPipeline.cs`, `Pipeline/ScraperResolver.cs`, `Program.cs` final, `appsettings.json` do worker, Dockerfile já existe (00-02).
- `ScrapeOpsService` no Web: `RunJobNowAsync(jobId)` (cria run + publica) e `GetRecentRunsAsync()`; tela `/operacoes` lista runs com atualização via `OrderProgressBroadcaster.ScrapeRunUpdated`.
- Testes com MassTransit TestHarness, Testcontainers (Postgres + RabbitMQ + Redis).

**Fora**
- Scrapers (01-03/01-04), sessões (01-02), catálogo/UI de produtos (01-06), Worker.Marketplace (02-04), alertas de DOM/smoke agendado (fase 06), `MatchRequested` (fase 03 — aqui só publicamos o evento `SupplierProductScraped` opcionalmente, flag desligada).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Contrato e publicador (Core + Web, agente `dotnet-core-data` em par)

`Messaging/Contracts/ScrapeRequested.cs` (substitui o de 00-06; campos novos no fim, defaults para compatibilidade de mensagens em trânsito):
```csharp
public enum ScrapeKind { Supplier, Marketplace }
public interface IScrapeRequested { long ScrapeRunId { get; } ScrapeKind Kind { get; } PlatformCode Platform { get; } }

public sealed record ScrapeRequested(
    int ScrapeJobId, PlatformCode Platform, ScrapeJobType JobType, int? CategoryId, IReadOnlyList<string> Keywords,
    Guid CorrelationId, DateTimeOffset RequestedAt,
    long ScrapeRunId = 0, ScrapeKind Kind = ScrapeKind.Supplier, int? MaxPages = null, int? MaxItems = null) : IScrapeRequested;
```
`ScrapeJobPublisher.PublishAsync` (00-08) passa a:
```csharp
foreach (var j in jobs)
{
    var run = new ScrapeRun { ScrapeJobId = j.Id, Status = ScrapeRunStatus.Pending };   // novo valor Pending já existe no enum (00-03)
    db.ScrapeRuns.Add(run); await db.SaveChangesAsync(ct);
    var p = j.Params.RootElement;
    var msg = new ScrapeRequested(j.Id, j.Platform.Code, j.JobType, j.CategoryId, j.Category?.Keywords ?? [], Guid.NewGuid(), DateTimeOffset.UtcNow,
        run.Id, role == PlatformRole.Supplier ? ScrapeKind.Supplier : ScrapeKind.Marketplace,
        p.TryGetProperty("maxPages", out var mp) ? mp.GetInt32() : null, p.TryGetProperty("maxItems", out var mi) ? mi.GetInt32() : null);
    await bus.Publish(msg, ctx => ctx.Headers.Set("scrape-kind", msg.Kind.ToString()), ct);
}
```
Roteamento: o consumer do Supplier **ignora** `Kind != Supplier` (return sem erro). Como a fila é quorum com TTL 12 h e a mensagem é pequena, o fan-out duplicado é aceitável até 02-04; se incomodar, cada `ConsumerDefinition` adiciona `e.UseFilter(new HeaderRoutingFilter("scrape-kind", "Supplier"))`.

### 2. `Runs/ScrapeRunTracker.cs` (Scraping.Core)

```csharp
public sealed class ScrapeRunTracker(IDbContextFactory<AppDbContext> factory, IProgressPublisher pub, TimeProvider clock, ILogger<ScrapeRunTracker> log)
{
    /// <summary>Idempotência: só quem conseguir mudar Pending→Running executa. Redelivery/duplicata recebe false.</summary>
    public async Task<bool> TryStartAsync(long runId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.ScrapeRuns.Where(r => r.Id == runId && r.Status == ScrapeRunStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ScrapeRunStatus.Running).SetProperty(r => r.StartedAt, clock.GetUtcNow()), ct);
        return rows == 1;
    }

    /// <summary>Run que caiu no meio (worker morreu): Running há mais que o TTL → volta a Pending para redelivery, ou Failed se já foi redelivered.</summary>
    public async Task<bool> TryResumeStaleAsync(long runId, TimeSpan staleAfter, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var limit = clock.GetUtcNow() - staleAfter;
        return await db.ScrapeRuns.Where(r => r.Id == runId && r.Status == ScrapeRunStatus.Running && r.StartedAt < limit)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.StartedAt, clock.GetUtcNow()).SetProperty(r => r.Error, "retomado após stale"), ct) == 1;
    }

    public async Task ProgressAsync(RunCounters c, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.ScrapeRuns.Where(r => r.Id == c.RunId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.ItemsFound, c.Found).SetProperty(r => r.ItemsFailed, c.Failed).SetProperty(r => r.BlocksDetected, c.Blocks), ct);
        await pub.PublishAsync(ProgressChannels.Scrapes, new ScrapeRunUpdated(c.RunId, c.JobId, c.Platform, ScrapeRunStatus.Running, c.Found, c.Failed, c.Blocks, clock.GetUtcNow()), ct);
    }

    public async Task FinishAsync(RunCounters c, ScrapeRunStatus status, string? error, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);   // finalização nunca é cancelada
        await db.ScrapeRuns.Where(r => r.Id == c.RunId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, status).SetProperty(r => r.FinishedAt, clock.GetUtcNow()).SetProperty(r => r.Error, error == null ? null : error[..Math.Min(error.Length, 4000)])
            .SetProperty(r => r.ItemsFound, c.Found).SetProperty(r => r.ItemsFailed, c.Failed).SetProperty(r => r.BlocksDetected, c.Blocks), CancellationToken.None);
        await pub.PublishAsync(ProgressChannels.Scrapes, new ScrapeRunUpdated(c.RunId, c.JobId, c.Platform, status, c.Found, c.Failed, c.Blocks, clock.GetUtcNow()), CancellationToken.None);
        log.LogInformation("scrape_run {Run} {Status}: found={Found} failed={Failed} blocks={Blocks} {Error}", c.RunId, status, c.Found, c.Failed, c.Blocks, error);
    }
}

public sealed class RunCounters(long runId, int jobId, PlatformCode platform)
{
    public long RunId => runId; public int JobId => jobId; public PlatformCode Platform => platform;
    private int _found, _failed, _blocks;
    public int Found => _found; public int Failed => _failed; public int Blocks => _blocks;
    public int IncFound() => Interlocked.Increment(ref _found); public int IncFailed() => Interlocked.Increment(ref _failed); public int IncBlocks() => Interlocked.Increment(ref _blocks);
}

/// <summary>Implementa IScrapeProgress (01-01): atualiza contadores e publica a cada N itens (throttle de Pub/Sub).</summary>
public sealed class ScrapeProgressReporter(RunCounters c, ScrapeRunTracker tracker, int publishEvery = 10) : IScrapeProgress
{
    public async ValueTask ItemFoundAsync(CancellationToken ct) { if (c.IncFound() % publishEvery == 0) await tracker.ProgressAsync(c, ct); }
    public async ValueTask ItemFailedAsync(string reason, CancellationToken ct) { c.IncFailed(); if ((c.Found + c.Failed) % publishEvery == 0) await tracker.ProgressAsync(c, ct); }
    public async ValueTask BlockDetectedAsync(BlockSignal signal, string url, CancellationToken ct) { c.IncBlocks(); await tracker.ProgressAsync(c, ct); }
}
```

### 3. Limites diários — `Runs/DailyQuota.cs`

```csharp
public sealed class QuotaOptions
{
    public const string Section = "Quota";
    public Dictionary<string, int> MaxPagesPerDay { get; init; } = new() { ["Rakumart"] = 4000, ["AliExpress"] = 2500, ["Shopee"] = 300, ["MercadoLivre"] = 5000 };
    public (int StartHour, int EndHour) AllowedWindowLocal { get; init; } = (6, 23);   // §5.1 C3 horários plausíveis (America/Sao_Paulo)
}

public sealed class DailyQuota(IConnectionMultiplexer redis, IOptions<QuotaOptions> opt, TimeProvider clock)
{
    private static readonly TimeZoneInfo Brt = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private string Key(PlatformCode p) => $"quota:{p}:{TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Brt):yyyyMMdd}";

    public async Task<bool> TryConsumeAsync(PlatformCode p, int pages, CancellationToken ct)
    {
        var db = redis.GetDatabase(); var key = Key(p);
        var total = await db.StringIncrementAsync(key, pages);
        if (total == pages) await db.KeyExpireAsync(key, TimeSpan.FromHours(36));
        if (total <= opt.Value.MaxPagesPerDay.GetValueOrDefault(p.ToString(), int.MaxValue)) return true;
        await db.StringDecrementAsync(key, pages); return false;
    }
    public async Task<int> RemainingAsync(PlatformCode p) { var v = await redis.GetDatabase().StringGetAsync(Key(p)); return Math.Max(0, opt.Value.MaxPagesPerDay[p.ToString()] - (int)(v.HasValue ? (long)v : 0)); }
    public bool InAllowedWindow() { var h = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Brt).Hour; return h >= opt.Value.AllowedWindowLocal.StartHour && h < opt.Value.AllowedWindowLocal.EndHour; }
}
```
`PageVisit` (01-01) passa a chamar `quota.TryConsumeAsync(platform, 1)` por página; ao estourar lança `QuotaExceededException` (o pipeline finaliza o run como `Succeeded` parcial com `error="quota diária atingida"` — não é falha).

### 4. Consumer e pipeline — `Worker.Supplier/`

```csharp
public sealed class SupplierScrapeConsumer(SupplierPipeline pipeline, ScrapeRunTracker tracker, IHostApplicationLifetime lifetime, ILogger<SupplierScrapeConsumer> log) : IConsumer<ScrapeRequested>
{
    public async Task Consume(ConsumeContext<ScrapeRequested> ctx)
    {
        var m = ctx.Message;
        if (m.Kind != ScrapeKind.Supplier) return;                       // roteamento (fan-out de 00-06)
        if (m.ScrapeRunId == 0) { log.LogWarning("ScrapeRequested legado sem ScrapeRunId (job {Job}); ignorado", m.ScrapeJobId); return; }

        // Cancelamento gracioso: token da mensagem + shutdown do host
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, lifetime.ApplicationStopping);

        var started = await tracker.TryStartAsync(m.ScrapeRunId, cts.Token)
                      || (ctx.GetRedeliveryCount() > 0 && await tracker.TryResumeStaleAsync(m.ScrapeRunId, TimeSpan.FromMinutes(60), cts.Token));
        if (!started) { log.LogInformation("run {Run} já processado/em andamento — duplicata ignorada", m.ScrapeRunId); return; }

        using var scope = log.BeginScope(new Dictionary<string, object> { ["ScrapeRunId"] = m.ScrapeRunId, ["CorrelationId"] = m.CorrelationId, ["Platform"] = m.Platform });
        using var activity = ChinaMarketActivitySource.Instance.StartActivity("scrape.supplier.run");
        await pipeline.RunAsync(m, cts.Token);
    }
}

public sealed class SupplierScrapeConsumerDefinition : ConsumerDefinition<SupplierScrapeConsumer>
{
    public SupplierScrapeConsumerDefinition() => EndpointName = Queues.ScrapeSupplier;
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator e, IConsumerConfigurator<SupplierScrapeConsumer> c, IRegistrationContext ctx)
    {
        MassTransitExtensions.ConfigureScrapeSupplierQueue(e);          // PrefetchCount=1, quorum, TTL (00-06)
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10))
            .Ignore<QuotaExceededException>().Ignore<NoProxyAvailableException>().Ignore<NoAccountAvailableException>());   // não adianta repetir
    }
}
```

```csharp
public sealed class SupplierPipeline(ScraperResolver scrapers, ISessionManager sessions, SupplierUpsertService upsert, ScrapeRunTracker tracker,
    DailyQuota quota, IConnectionMultiplexer redis, IDbContextFactory<AppDbContext> factory, IOptions<PipelineOptions> opt, ChinaMarketMetrics metrics, ILogger<SupplierPipeline> log)
{
    public async Task RunAsync(ScrapeRequested m, CancellationToken ct)
    {
        var counters = new RunCounters(m.ScrapeRunId, m.ScrapeJobId, m.Platform);
        var scraper = scrapers.For(m.Platform);                                          // IRakumartScraper | IAliExpressScraper
        var host = new Uri(await PlatformBaseUrlAsync(m.Platform, ct)).Host;

        // Pré-checks baratos: breaker aberto, janela horária, quota
        if (await DomainCircuitState.OpenUntilAsync(redis, host) is { } until && until > DateTimeOffset.UtcNow)
        { await tracker.FinishAsync(counters, ScrapeRunStatus.Blocked, $"circuit breaker aberto até {until:u}", ct); return; }
        if (!quota.InAllowedWindow()) { await tracker.FinishAsync(counters, ScrapeRunStatus.Failed, "fora da janela horária permitida", ct); return; }
        if (await quota.RemainingAsync(m.Platform) == 0) { await tracker.FinishAsync(counters, ScrapeRunStatus.Succeeded, "quota diária já esgotada", ct); return; }

        var keywords = m.Keywords.Count > 0 ? m.Keywords : await CategoryKeywordsAsync(m.CategoryId, ct);
        if (keywords.Count == 0) { await tracker.FinishAsync(counters, ScrapeRunStatus.Failed, "sem keywords", ct); return; }

        BotSessionLease? lease = null; var outcome = SessionOutcome.Ok; string? error = null; var status = ScrapeRunStatus.Succeeded;
        try
        {
            lease = await sessions.AcquireAsync(m.Platform, SessionPurpose.Scrape, ct);
            var ctx = new ScrapeContext(m.ScrapeRunId, m.CorrelationId, lease.Context, keywords, m.CategoryId,
                new ScrapeLimits(m.MaxPages ?? opt.Value.DefaultMaxPages, m.MaxItems ?? opt.Value.DefaultMaxItems, opt.Value.MaxRunDuration),
                new ScrapeProgressReporter(counters, tracker)) { Logger = log };

            await foreach (var dto in scraper.ScrapeAsync(ctx, ct).WithCancellation(ct))
            {
                try { await upsert.UpsertAsync(dto, m.CategoryId, ct); }
                catch (DbUpdateException ex) { counters.IncFailed(); log.LogWarning(ex, "Upsert falhou para {Ext}", dto.ExternalId); }   // 1 item ruim não derruba o run
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { status = ScrapeRunStatus.Failed; error = "cancelado (shutdown)"; outcome = SessionOutcome.Cancelled; }
        catch (BlockedException ex)       { status = ScrapeRunStatus.Blocked; error = ex.Message; outcome = SessionOutcome.Blocked; }
        catch (BrokenCircuitException ex) { status = ScrapeRunStatus.Blocked; error = "circuit breaker: " + ex.Message; outcome = SessionOutcome.Suspicious; }
        catch (QuotaExceededException)    { status = ScrapeRunStatus.Succeeded; error = "quota diária atingida (parcial)"; }
        catch (LocaleMismatchException ex){ status = ScrapeRunStatus.Failed; error = ex.Message; outcome = SessionOutcome.Suspicious; }
        catch (ScrapeInfrastructureException ex) { status = ScrapeRunStatus.Failed; error = ex.Message; outcome = SessionOutcome.NetworkError; throw; }   // sem sessão/proxy: sobe p/ DLQ após retries ignorados
        catch (PlaywrightException ex)    { status = ScrapeRunStatus.Failed; error = ex.Message; outcome = SessionOutcome.NetworkError; }
        catch (Exception ex)              { status = ScrapeRunStatus.Failed; error = ex.ToString(); outcome = SessionOutcome.Suspicious; log.LogError(ex, "Falha inesperada no run {Run}", m.ScrapeRunId); }
        finally
        {
            if (lease is not null) await sessions.ReleaseAsync(lease, outcome, CancellationToken.None);
            await tracker.FinishAsync(counters, status, error, CancellationToken.None);
            metrics.ScrapePages.Add(0);   // no-op: mantém o instrumento vivo; contagem real ocorre por página (01-01)
        }
    }
}

public sealed class ScraperResolver(IRakumartScraper rakumart, IAliExpressScraper ali)
{
    public IScraper<SupplierProductDto> For(PlatformCode p) => p switch
    {
        PlatformCode.Rakumart => rakumart, PlatformCode.AliExpress => ali,
        _ => throw new NotSupportedException($"Worker.Supplier não atende {p}"),
    };
}
public sealed class PipelineOptions { public const string Section = "Pipeline"; public int DefaultMaxPages { get; init; } = 5; public int DefaultMaxItems { get; init; } = 500; public TimeSpan MaxRunDuration { get; init; } = TimeSpan.FromMinutes(45); }
```

### 5. `Program.cs` final do Worker.Supplier

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog((sp, lc) => lc.ReadFrom.Configuration(builder.Configuration).Enrich.FromLogContext().Enrich.WithProperty("Application", "ChinaMarket.Worker.Supplier"));
builder.Services.AddChinaMarketTelemetry(builder.Configuration, "ChinaMarket.Worker.Supplier");     // 00-07
builder.Services.AddChinaMarketData(builder.Configuration.GetConnectionString("Postgres")!);      // 00-03
builder.Services.AddChinaMarketRedis(builder.Configuration);                                      // 00-06
builder.Services.AddChinaMarketFx(builder.Configuration);                                         // 00-08 (IFxRateProvider p/ price_brl)
builder.Services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>();   // 01-02
builder.Services.AddChinaMarketScraping(builder.Configuration);                                   // 01-01
builder.Services.AddChinaMarketSessions(builder.Configuration);                                   // 01-02
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.Configure<QuotaOptions>(builder.Configuration.GetSection(QuotaOptions.Section));
builder.Services.Configure<PipelineOptions>(builder.Configuration.GetSection(PipelineOptions.Section));
builder.Services.AddSingleton<DailyQuota>().AddSingleton<ScrapeRunTracker>();
builder.Services.AddSingleton<RakumartParser>().AddSingleton<IRakumartScraper, RakumartScraper>();          // 01-03
builder.Services.AddSingleton<AliExpressParser>().AddSingleton<IAliExpressScraper, AliExpressScraper>();    // 01-04
builder.Services.AddSingleton<SliderCaptchaHandler>().AddSingleton<ICaptchaSolver, NoopCaptchaSolver>().AddSingleton<ICaptchaSolver, HumanQueueCaptchaSolver>();
builder.Services.AddScoped<SupplierUpsertService>().AddScoped<SupplierPipeline>().AddSingleton<ScraperResolver>();
builder.Services.AddChinaMarketMassTransit(builder.Configuration, x => x.AddConsumer<SupplierScrapeConsumer, SupplierScrapeConsumerDefinition>());
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(90));   // tempo para FinishAsync + ReleaseAsync no SIGTERM
await builder.Build().RunAsync();
```
`appsettings.json` do worker: seções `Browser`, `Throttle`, `BlockDetector`, `Sessions`, `Proxies`, `Quota`, `Pipeline`, `Rakumart`, `AliExpress`, `Captcha` com os defaults dos specs; segredos (proxy, solver) via env/user-secrets. Docker: `stop_grace_period: 90s` no serviço `worker-supplier` (00-02).

### 6. Web: `ScrapeOpsService` e tela de Operações (mínimo funcional)

`src/ChinaMarket.Web/Services/ScrapeOpsService.cs`:
```csharp
public sealed class ScrapeOpsService(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, IConnectionMultiplexer redis)
{
    public async Task<long> RunJobNowAsync(int jobId, CancellationToken ct)   // mesmo código de ScrapeJobPublisher para 1 job
    { /* cria scrape_run Pending, publica ScrapeRequested com ScrapeRunId, retorna run.Id */ }

    public async Task<IReadOnlyList<ScrapeRunRow>> GetRecentRunsAsync(int take, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScrapeRuns.AsNoTracking().OrderByDescending(r => r.Id).Take(take)
            .Select(r => new ScrapeRunRow(r.Id, r.ScrapeJob.Platform.Code, r.ScrapeJob.Category!.Name, r.Status, r.ItemsFound, r.ItemsFailed, r.BlocksDetected, r.StartedAt, r.FinishedAt, r.Error)).ToListAsync(ct);
    }
    public async Task<IReadOnlyDictionary<string, DateTimeOffset?>> GetCircuitStatesAsync(IEnumerable<string> hosts) { /* DomainCircuitState.OpenUntilAsync por host */ }
}
```
`Components/Pages/Ops/Index.razor` (agente `blazor-mudblazor-ui`): `MudTable<ScrapeRunRow>` com os últimos 50 runs, `MudChip` colorido por status, botão "Executar agora" por `scrape_job` (`RunJobNowAsync`), `MudChipSet` "Breakers" por domínio; assina `OrderProgressBroadcaster.ScrapeRunUpdated` e atualiza a linha correspondente com `InvokeAsync(StateHasChanged)`; `IAsyncDisposable` cancela a assinatura.

## Critérios de aceite (Given/When/Then)

1. **Given** `scrape_job` 1 (Rakumart/Fones TWS) habilitado, **When** `SupplierScrapeJob` roda, **Then** existe `scrape_run` `Pending` **antes** da mensagem e a mensagem carrega `ScrapeRunId` = esse id e `Kind=Supplier`.
2. **Given** a mesma mensagem entregue 2× (redelivery), **When** consumida, **Then** o scraper executa 1×; a 2ª entrega loga "duplicata" e é ack'ada sem erro.
3. **Given** `Kind=Marketplace`, **When** chega no Worker.Supplier, **Then** ignorada (ack) sem criar sessão.
4. **Given** scraper fake que emite 25 itens e 3 `ParseException`, **When** run completo, **Then** `scrape_run`: `Succeeded`, `items_found=25`, `items_failed=3`, `finished_at` preenchido; `ScrapeRunUpdated` publicado ≥ 3× (a cada 10 + final) no canal `scrapes:progress`; 25 `supplier_product` + 25 `price_history`.
5. **Given** scraper fake que lança `BlockedException` após 5 itens, **Then** run `Blocked` com `blocks_detected=1`, `error` com o sinal; `ReleaseAsync` chamado com `SessionOutcome.Blocked`; mensagem **não** vai para retry (ack).
6. **Given** `DomainCircuitState` aberto para o host, **When** run inicia, **Then** finaliza `Blocked` em < 500 ms sem `AcquireAsync`.
7. **Given** `Quota.MaxPagesPerDay[Rakumart]=3`, **When** run precisa de 10 páginas, **Then** para na 4ª com `QuotaExceededException`, run `Succeeded` com `error="quota diária atingida (parcial)"` e itens já coletados persistidos.
8. **Given** run em andamento, **When** o host recebe SIGTERM (`lifetime.StopApplication()`), **Then** em ≤ 90 s o run está `Failed` com `error="cancelado (shutdown)"`, sessão liberada (`Cancelled`), storageState salvo, e a mensagem volta à fila (nack por cancelamento) — o próximo worker faz `TryResumeStaleAsync` só após 60 min; antes disso recebe `false` e loga duplicata.
9. **Given** `NoProxyAvailableException`, **Then** run `Failed` com mensagem clara, sem retries (`Ignore<>`), mensagem para `scrape.supplier_error` (DLQ) visível no painel RabbitMQ.
10. **Given** tela `/operacoes` aberta, **When** um run progride, **Then** a linha atualiza (`items_found`) sem reload, via `OrderProgressBroadcaster`.

## Testes

- `tests/ChinaMarket.ScraperTests/Pipeline/SupplierScrapeConsumerTests.cs` (`[Trait("Category","Pipeline")]`, MassTransit `AddMassTransitTestHarness` + Testcontainers Postgres/Redis; `ISessionManager`, `IRakumartScraper` substituídos por fakes que devolvem `IAsyncEnumerable` programável): cenários 2–7, 9.
- `ScrapeRunTrackerTests` (`Category=Data`): `TryStart_OnlyOnce` (2 tasks concorrentes → exatamente 1 `true`), `TryResumeStale_respeita_janela`, `Finish_trunca_error_4000`.
- `DailyQuotaTests` (Redis): consumo, estouro com rollback, chave por dia BRT, janela horária com `FakeTimeProvider`.
- `SupplierPipelineShutdownTests`: cenário 8 com `IHostApplicationLifetime` fake e scraper que aguarda o token.
- `ScrapeRequestedCompatibilityTests` (`Category=Messaging`): JSON de mensagem no formato antigo (sem `ScrapeRunId`) desserializa com `ScrapeRunId=0` e é ignorado com warning.
- Integração ponta a ponta (`[Trait("Category","Integration")]`, Testcontainers Postgres + RabbitMQ + Redis, ver 01-07): publica `ScrapeRequested` real → consumer real → scraper fake → linhas no banco → evento Redis recebido por um `IProgressSubscriber` de teste.

## Definition of Done (checklist)

- [ ] `ScrapeRequested` estendido (`ScrapeRunId`, `Kind`, `MaxPages`, `MaxItems`) + `IScrapeRequested`/`ScrapeKind`; `ScrapeJobPublisher` cria `scrape_run` antes de publicar; header `scrape-kind`
- [ ] `ScrapeRunTracker`, `RunCounters`, `ScrapeProgressReporter`, `DailyQuota`/`QuotaOptions`, `QuotaExceededException` em `Scraping.Core/Runs` (reutilizáveis por 02-04)
- [ ] `SupplierScrapeConsumer` + `Definition` (prefetch 1, retries com `Ignore<>`), `SupplierPipeline`, `ScraperResolver`, `PipelineOptions`
- [ ] Idempotência (`Pending→Running`), retomada de stale, cancelamento gracioso (`ShutdownTimeout` 90 s, `stop_grace_period`), pré-checks de breaker/janela/quota
- [ ] `Program.cs` completo; placeholder `ScrapeRequestedConsumer` de 00-06 removido; `appsettings.json` com todas as seções
- [ ] `ScrapeOpsService` (`RunJobNowAsync`, `GetRecentRunsAsync`, `GetCircuitStatesAsync`) e `/operacoes` com runs ao vivo
- [ ] Testes `Pipeline`, `Data`, `Messaging`, `Integration` verdes; `dotnet build -warnaserror`
- [ ] Execução real em dev: `docker compose --profile workers up worker-supplier`, "Executar agora" no job 1 → run `Succeeded` com `items_found > 0` e linhas em `supplier_product`

## Riscos e observações

- **Mensagens em trânsito** durante o deploy do contrato novo: `ScrapeRunId=0` é ignorado com warning; runs desses jobs simplesmente não acontecem até o próximo cron (aceitável; 6 h).
- **Redelivery + scraper longo**: um run de 45 min com `x-message-ttl` de 12 h e prefetch 1 não tem ack até o fim; RabbitMQ quorum com `consumer_timeout` padrão de 30 min **fecha o canal** — ajustar `consumer_timeout` no broker (00-02: `rabbitmq.conf` → `consumer_timeout = 3600000`) ou reduzir `MaxRunDuration` para 25 min. Preferência: 25 min + mais runs menores (por categoria já é assim).
- **Stale resume** de 60 min pode reprocessar um run que ainda está vivo em outro worker lento (só com 2+ réplicas). Como `upsert` é idempotente, o dano é duplicar `price_history` naquele horário — aceitável; a fase 06 pode usar lock Redis por run.
- **Fan-out para `scrape.marketplace`** continua até 02-04 consumir de verdade; mensagens `Supplier` acumuladas lá expiram pelo TTL de 12 h.
- **`Succeeded` com erro textual** (quota parcial) pode confundir na UI — a tela mostra `MudTooltip` com `error` mesmo em sucesso; a fase 06 pode introduzir `PartialSuccess` no enum (requer migration do CHECK).

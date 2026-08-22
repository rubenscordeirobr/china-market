# 02 — Worker.Purchase: consumer, locks Redis, timeout, DLQ e evidências

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot |
| Depende de | 05-01, 00-04 (MassTransit), 00-05 (Redis), 01-02 (SessionManager / Scraping.Core) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Transformar o esqueleto `ChinaMarket.Worker.Purchase` em um consumidor robusto de `PurchaseRequested`: um pedido por vez (`PrefetchCount=1`), idempotente por status, com lock distribuído por (plataforma, conta), timeout global de 15 min, retry Polly apenas para falhas de rede/sessão, DLQ para falhas de seletor, publicação de `OrderStepChanged` a cada passo e captura de evidências (screenshot + trace) via `IEvidenceStore`. Este spec entrega a **orquestração**; os passos de navegação são plugados pelos specs 05-03/04/05/06 através de `IPurchaseFlow`.

## Contexto (arquitetura)

- §4.1 passos 12–14: `MQ → W: Consome PurchaseRequested`; `W → DB: Queued → Running (lock otimista)`; `W → SM: AcquireSession(platform)`.
- §4.3: **Concorrência** — lock Redis `lock:purchase:{platform}:{account}`; **Retry** — Polly 3x backoff, falha de seletor → DLQ + alerta, falha de rede → nova sessão/proxy; **Timeout** — 15 min → `Failed`; **Evidências** — screenshot + trace no Object Storage vinculados em `purchase_event`.
- §1 e §7: Purchase Worker com `prefetch=1`; fila `purchase` com prioridade máxima; eventos de progresso via Redis Pub/Sub → `OrderProgressBroadcaster` → `OrderHub`.
- §4.4: o fluxo difere por fornecedor — por isso `IPurchaseFlow` é resolvido por `PlatformCode`.

## Escopo

**Dentro**
- `PurchaseRequestedConsumer`, `CheckoutApprovedConsumer` (mesma infra; lógica em 05-06), `PurchaseOrchestrator`.
- `IPurchaseLock` (Redis `SET NX PX` + renovação via script Lua), `PurchaseOptions`.
- `IEvidenceStore` com `DiskEvidenceStore` e `S3EvidenceStore` (MinIO/S3 via AWSSDK.S3).
- Classificação de exceções (`TransientPurchaseException` vs `SelectorPurchaseException` vs `HumanRequiredException`).
- Configuração MassTransit (retry, DLQ `purchase_error`, `ConcurrentMessageLimit=1`).

**Fora**
- Login, CAPTCHA, add-to-cart, checkout (05-03 a 05-06).
- Dashboard (05-07).

## Tarefas

### 1. Opções — `src/ChinaMarket.Worker.Purchase/PurchaseOptions.cs`

```csharp
public sealed class PurchaseOptions
{
    public const string Section = "Purchase";
    public decimal PriceTolerancePct { get; init; } = 5m;
    public TimeSpan JobTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan LockTtl { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan LockRenewEvery { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan HumanWaitTimeout { get; init; } = TimeSpan.FromMinutes(10);   // 05-03: quanto o worker espera o CAPTCHA
    public bool Headless { get; init; } = true;
    public string EvidenceProvider { get; init; } = "Disk";                        // Disk | S3
}
```

`appsettings.json` do worker: `"Purchase": { "PriceTolerancePct": 5, "EvidenceProvider": "Disk" }`, `"Evidence:Disk:Root": "/data/evidence"`, `"Evidence:S3": { "Bucket": "chinamarket-evidence", "ServiceUrl": "http://minio:9000", "PublicBaseUrl": "http://localhost:9000/chinamarket-evidence" }`. Credenciais S3 vêm de variáveis de ambiente/Vault, nunca do JSON.

### 2. Lock distribuído — `src/ChinaMarket.Worker.Purchase/Locking/RedisPurchaseLock.cs`

```csharp
public interface IPurchaseLock
{
    Task<IPurchaseLockHandle?> TryAcquireAsync(string platform, string account, CancellationToken ct);
}
public interface IPurchaseLockHandle : IAsyncDisposable { string Key { get; } }

public sealed class RedisPurchaseLock(IConnectionMultiplexer redis, IOptions<PurchaseOptions> opt, ILogger<RedisPurchaseLock> log) : IPurchaseLock
{
    private const string ReleaseLua = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) else return 0 end";
    private const string RenewLua   = "if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('PEXPIRE', KEYS[1], ARGV[2]) else return 0 end";

    public async Task<IPurchaseLockHandle?> TryAcquireAsync(string platform, string account, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var key = $"lock:purchase:{platform}:{account}".ToLowerInvariant();
        var token = Guid.NewGuid().ToString("N");
        var ok = await db.StringSetAsync(key, token, opt.Value.LockTtl, When.NotExists);
        if (!ok) { log.LogWarning("Lock {Key} ocupado", key); return null; }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renew = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(opt.Value.LockRenewEvery);
            while (await timer.WaitForNextTickAsync(cts.Token))
            {
                var r = (int)await db.ScriptEvaluateAsync(RenewLua, [key], [token, (long)opt.Value.LockTtl.TotalMilliseconds]);
                if (r == 0) { log.LogError("Lock {Key} perdido durante renovação", key); break; }
            }
        }, cts.Token);

        return new Handle(key, async () =>
        {
            cts.Cancel();
            try { await renew; } catch (OperationCanceledException) { }
            await db.ScriptEvaluateAsync(ReleaseLua, [key], [token]);
        });
    }

    private sealed class Handle(string key, Func<Task> release) : IPurchaseLockHandle
    {
        public string Key => key;
        public async ValueTask DisposeAsync() => await release();
    }
}
```

A `account` é o `platform_account.id` escolhido pelo `SessionManager`; antes de saber a conta, o worker adquire um lock de plataforma (`lock:purchase:{platform}:*` não existe em Redis — use `account = "any"` apenas se a plataforma tiver 1 conta, que é o caso inicial; quando houver múltiplas, o `SessionManager.AcquireAsync` retorna a conta e o lock é tentado por conta em loop).

### 3. Evidências — `src/ChinaMarket.Scraping.Core/Evidence/IEvidenceStore.cs`

```csharp
public interface IEvidenceStore
{
    /// Retorna URL (ou caminho servível) para gravar em purchase_event.screenshot_url.
    Task<string> SaveAsync(Guid orderId, string step, ReadOnlyMemory<byte> content, string contentType, string extension, CancellationToken ct);
}

public sealed class DiskEvidenceStore(IOptions<DiskEvidenceOptions> o) : IEvidenceStore
{
    public async Task<string> SaveAsync(Guid orderId, string step, ReadOnlyMemory<byte> content, string contentType, string ext, CancellationToken ct)
    {
        var rel = Path.Combine(orderId.ToString("N"), $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{step}.{ext}");
        var full = Path.Combine(o.Value.Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllBytesAsync(full, content.ToArray(), ct);
        return $"{o.Value.PublicBaseUrl.TrimEnd('/')}/{rel.Replace('\\', '/')}";   // Web serve /evidence via StaticFiles do mesmo volume
    }
}

public sealed class S3EvidenceStore(IAmazonS3 s3, IOptions<S3EvidenceOptions> o) : IEvidenceStore
{
    public async Task<string> SaveAsync(Guid orderId, string step, ReadOnlyMemory<byte> content, string contentType, string ext, CancellationToken ct)
    {
        var key = $"{orderId:N}/{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{step}.{ext}";
        using var ms = new MemoryStream(content.ToArray());
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = o.Value.Bucket, Key = key, InputStream = ms, ContentType = contentType }, ct);
        return $"{o.Value.PublicBaseUrl.TrimEnd('/')}/{key}";
    }
}
```

Helper `EvidenceCapture` em `Worker.Purchase/Evidence/`: `Task<string> ScreenshotAsync(IPage page, Guid orderId, string step, CancellationToken ct)` (`page.ScreenshotAsync(new(){ FullPage = false, Type = ScreenshotType.Jpeg, Quality = 70 })`) e `Task<string?> SaveTraceAsync(IBrowserContext ctx, Guid orderId, CancellationToken ct)` (`ctx.Tracing.StopAsync(new(){ Path = tmp })` → `SaveAsync(..., "application/zip", "zip")`). Registro condicional em `Program.cs` conforme `Purchase:EvidenceProvider`. O Web mapeia `app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider("/data/evidence"), RequestPath = "/evidence" })` protegido por `[Authorize]` via middleware simples (evidências contêm dados de conta).

### 4. Exceções de classificação — `src/ChinaMarket.Worker.Purchase/Flows/PurchaseExceptions.cs`

```csharp
public abstract class PurchaseException(string msg, Exception? inner = null) : Exception(msg, inner);
public sealed class TransientPurchaseException(string msg, Exception? inner = null) : PurchaseException(msg, inner);  // rede, timeout de navegação, sessão expirada sem conseguir relogar, proxy caiu
public sealed class SelectorPurchaseException(string step, string selector, Exception? inner = null)
    : PurchaseException($"Seletor '{selector}' não encontrado no passo {step}", inner) { public string Step => step; }
public sealed class HumanRequiredException(string reason, string screenshotUrl) : PurchaseException(reason) { public string ScreenshotUrl => screenshotUrl; }
public sealed class PriceMismatchException(decimal expected, decimal actual, decimal pct) : PurchaseException($"Preço {actual} difere de {expected} em {pct:F2}%") { /* props */ }
```

### 5. Contrato de fluxo — `src/ChinaMarket.Worker.Purchase/Flows/IPurchaseFlow.cs`

```csharp
public sealed record PurchaseContext(PurchaseOrder Order, PurchaseOrderItem Item, ProductVariant Variant, SupplierProduct Product,
                                     BotSession Session, IBrowserContext Browser, IPage Page, CancellationToken Ct);

public interface IPurchaseFlow
{
    PlatformCode Platform { get; }
    Task EnsureLoggedInAsync(PurchaseContext ctx);           // 05-03
    Task<CartResult> AddToCartAsync(PurchaseContext ctx);    // 05-04 / 05-05
    Task<CheckoutResult> AdvanceCheckoutAsync(PurchaseContext ctx); // 05-06 — para antes do pagamento
    Task ClearCartAsync(PurchaseContext ctx);                // 05-06 — cancelamento
}
public sealed record CartResult(decimal UnitPriceOrig, int Qty, decimal TotalOrig, string ScreenshotUrl);
public sealed record CheckoutResult(string PaymentPageUrl, string ScreenshotUrl, decimal TotalOrig, decimal? ShippingOrig);
```

Resolução: `services.AddKeyedScoped<IPurchaseFlow, AliExpressPurchaseFlow>(PlatformCode.AliExpress)` etc.; o orquestrador usa `IServiceProvider.GetRequiredKeyedService<IPurchaseFlow>(order.Platform.Code)`.

### 6. Orquestrador — `src/ChinaMarket.Worker.Purchase/PurchaseOrchestrator.cs`

```csharp
public sealed class PurchaseOrchestrator(IDbContextFactory<AppDbContext> factory, IOrderTransitioner tx, IPurchaseLock locks,
    ISessionManager sessions, PlaywrightSessionFactory ctxFactory, IBrowserProvider browsers, IServiceProvider sp,
    EvidenceCapture evidence, IOptions<PurchaseOptions> opt, ILogger<PurchaseOrchestrator> log)
{
    public async Task RunAsync(Guid orderId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var order = await db.PurchaseOrders.AsNoTracking()
            .Include(o => o.Platform).Include(o => o.Items).ThenInclude(i => i.ProductVariant).ThenInclude(v => v.SupplierProduct)
            .FirstOrDefaultAsync(o => o.Id == orderId, ct);
        if (order is null) { log.LogWarning("Pedido {Id} inexistente — descartando", orderId); return; }
        if (!OrderStateMachine.IsWorkerProcessable(order.Status)) { log.LogInformation("Pedido {Id} em {S}: mensagem duplicada ignorada", orderId, order.Status); return; }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(opt.Value.JobTimeout);
        var token = timeoutCts.Token;

        var session = await sessions.AcquireAsync(order.Platform.Code, SessionPurpose.Purchase, token);
        await using var handle = await locks.TryAcquireAsync(order.Platform.Code.ToString(), session.PlatformAccountId.ToString(), token)
            ?? throw new TransientPurchaseException("Conta ocupada por outro pedido");   // MassTransit faz redelivery com delay

        await tx.TransitionAsync(orderId, OrderStatus.Running, OrderSteps.SessionAcquired, $"Sessão {session.Id} / conta {session.PlatformAccountId}", ct: token);

        var browser = await browsers.GetAsync(token);
        await using var bctx = await ctxFactory.CreateContextAsync(browser, session, token);
        await bctx.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = false });
        var page = await bctx.NewPageAsync();
        var flow = sp.GetRequiredKeyedService<IPurchaseFlow>(order.Platform.Code);
        var pctx = new PurchaseContext(order, order.Items.Single(), order.Items.Single().ProductVariant, order.Items.Single().ProductVariant.SupplierProduct, session, bctx, page, token);
        var outcome = SessionOutcome.Ok;
        try
        {
            await flow.EnsureLoggedInAsync(pctx);
            var cart = await flow.AddToCartAsync(pctx);
            await tx.TransitionAsync(orderId, OrderStatus.AddedToCart, OrderSteps.AwaitingApproval,
                $"Carrinho verificado: {cart.Qty} × {cart.UnitPriceOrig:F2} = {cart.TotalOrig:F2}", cart.ScreenshotUrl, cart, ct: ct);
        }
        catch (PriceMismatchException e)
        {
            var shot = await evidence.ScreenshotAsync(page, orderId, OrderSteps.PriceMismatch, CancellationToken.None);
            await tx.TransitionAsync(orderId, OrderStatus.PriceChanged, OrderSteps.PriceMismatch, e.Message, shot, new { e.Expected, e.Actual, e.Pct }, EventLevel.Warn, CancellationToken.None);
        }
        catch (HumanRequiredException e)
        {   // 05-03 já transicionou para AwaitingHuman e aguardou; se chegou aqui é timeout humano
            await tx.TransitionAsync(orderId, OrderStatus.Failed, OrderSteps.Failed, $"Intervenção humana não concluída: {e.Message}", e.ScreenshotUrl, level: EventLevel.Error, ct: CancellationToken.None);
            outcome = SessionOutcome.Blocked;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            await FailAsync(orderId, page, bctx, "Timeout global de 15 min excedido");
        }
        catch (SelectorPurchaseException e)
        {
            await FailAsync(orderId, page, bctx, e.Message);
            throw;   // vai para DLQ sem retry (ver config MassTransit)
        }
        catch (TransientPurchaseException e)
        {
            outcome = SessionOutcome.NetworkError;
            await tx.AppendEventAsync(orderId, OrderSteps.Failed, $"Falha transitória: {e.Message} — nova tentativa", level: EventLevel.Warn, ct: CancellationToken.None);
            throw;   // Polly/MassTransit retry
        }
        finally
        {
            await sessions.ReleaseAsync(session, outcome, CancellationToken.None);
        }
    }

    private async Task FailAsync(Guid orderId, IPage page, IBrowserContext bctx, string reason)
    {
        var shot = await evidence.ScreenshotAsync(page, orderId, OrderSteps.Failed, CancellationToken.None);
        var trace = await evidence.SaveTraceAsync(bctx, orderId, CancellationToken.None);
        await tx.TransitionAsync(orderId, OrderStatus.Failed, OrderSteps.Failed, reason, shot, new { trace }, EventLevel.Error, CancellationToken.None);
    }
}
```

Observação: a transição `Running → Failed` só é válida se o pedido ainda está em `Running`; se o fluxo já levou a `AwaitingHuman` (05-03), `FailAsync` continua válido porque `AwaitingHuman → Failed` é permitido (05-01).

### 7. Consumer e configuração MassTransit — `src/ChinaMarket.Worker.Purchase/Consumers/PurchaseRequestedConsumer.cs`

```csharp
public sealed class PurchaseRequestedConsumer(PurchaseOrchestrator orchestrator) : IConsumer<PurchaseRequested>
{
    public Task Consume(ConsumeContext<PurchaseRequested> context) => orchestrator.RunAsync(context.Message.OrderId, context.CancellationToken);
}

public sealed class PurchaseRequestedConsumerDefinition : ConsumerDefinition<PurchaseRequestedConsumer>
{
    public PurchaseRequestedConsumerDefinition() { EndpointName = "purchase"; ConcurrentMessageLimit = 1; }
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator e, IConsumerConfigurator<PurchaseRequestedConsumer> c, IRegistrationContext ctx)
    {
        e.PrefetchCount = 1;
        e.UseMessageRetry(r =>
        {
            r.Exponential(3, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10));
            r.Handle<TransientPurchaseException>();
            r.Ignore<SelectorPurchaseException>();
            r.Ignore<InvalidOrderTransitionException>();
        });
        e.UseDelayedRedelivery(r => { r.Intervals(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3)); r.Handle<TransientPurchaseException>(ex => ex.Message.Contains("Conta ocupada")); });
        e.DiscardSkippedMessages();
        // Falhas não tratadas/ignoradas → fila purchase_error (DLQ padrão do MassTransit) + alerta
    }
}
```

Em `Program.cs`: `x.AddConsumer<PurchaseRequestedConsumer, PurchaseRequestedConsumerDefinition>(); x.UsingRabbitMq((ctx, cfg) => { cfg.Host(...); cfg.UseDelayedMessageScheduler(); cfg.ConfigureEndpoints(ctx); });`. Um `IConsumeObserver` (`DlqAlertObserver`) loga em nível `Critical` e publica `OrderStepChanged(level=Error)` quando uma mensagem é movida para `_error`, para a página mostrar "Falha permanente — ver DLQ".

Cancelamento cooperativo: `CancelAsync` (05-06) grava `Cancelled` e publica `PurchaseCancelRequested(orderId)`; um `InMemoryCancelRegistry` no worker mantém `ConcurrentDictionary<Guid, CancellationTokenSource>`; o orquestrador registra o seu `timeoutCts` lá e um `PurchaseCancelRequestedConsumer` chama `Cancel()`. Na captura de `OperationCanceledException` verifique o status atual: se já é `Cancelled`, apenas chame `flow.ClearCartAsync` com `CancellationToken.None` (best-effort, 60 s) e saia.

### 8. `Program.cs` do worker

`AddDbContextFactory`, `AddStackExchangeRedis`, `AddScoped<IOrderTransitioner, OrderTransitioner>()`, `AddSingleton<IPurchaseLock, RedisPurchaseLock>()`, `AddSingleton<IBrowserProvider, SharedChromiumProvider>()` (1 Chromium por processo, `Headless = opt.Headless`), `AddScoped<PurchaseOrchestrator>()`, `AddScoped<EvidenceCapture>()`, flows keyed, `AddHealthChecks().AddRedis().AddRabbitMQ().AddNpgSql()`. Serilog → Seq com enricher `OrderId` via `LogContext.PushProperty`.

## Critérios de aceite

- **Given** pedido `Queued`, **When** o consumer recebe `PurchaseRequested`, **Then** status vai para `Running` com evento `SessionAcquired`, lock `lock:purchase:aliexpress:{account}` existe no Redis com TTL ≤ 15 min, e ao terminar o lock é removido.
- **Given** mesma mensagem entregue duas vezes (redelivery), **When** o pedido já está em `AddedToCart`, **Then** o consumer retorna sem abrir navegador e sem gravar eventos.
- **Given** lock já ocupado por outro pedido da mesma conta, **When** o consumer roda, **Then** lança `TransientPurchaseException("Conta ocupada")`, a mensagem é reagendada (delayed redelivery 1 min) e o pedido permanece `Queued`.
- **Given** `SelectorPurchaseException` no fluxo, **When** ocorre, **Then** pedido vai para `Failed` com screenshot + trace, mensagem vai para `purchase_error` sem retry, alerta `Critical` logado.
- **Given** `TransientPurchaseException`, **When** ocorre, **Then** até 3 retries com backoff; evento `warn` por tentativa; só após a 3ª falha MassTransit move para `_error` e o `DlqAlertObserver` transiciona para `Failed`.
- **Given** fluxo que demora mais de 15 min, **When** o timeout dispara, **Then** pedido vai para `Failed("Timeout global")`, navegador é fechado e sessão liberada.
- **Given** `Purchase:EvidenceProvider=S3`, **When** um screenshot é salvo, **Then** objeto existe no bucket e `screenshot_url` é a URL pública.

## Testes

- `RedisPurchaseLockTests` (Testcontainers Redis): aquisição exclusiva; 2ª aquisição retorna `null`; renovação estende `PTTL`; `DisposeAsync` não apaga lock de outro token (script Lua com token diferente).
- `PurchaseOrchestratorTests` (Postgres + Redis via Testcontainers, `IPurchaseFlow` fake com NSubstitute, `IBrowserProvider` fake retornando `IBrowser` de Playwright headless real em `about:blank`): idempotência por status; caminho feliz `Queued → Running → AddedToCart`; `PriceMismatchException → PriceChanged`; `SelectorPurchaseException → Failed` + rethrow; timeout com `JobTimeout = 2s` e flow que aguarda 10 s.
- `ConsumerRetryTests` com `MassTransit.Testing` (`AddMassTransitTestHarness`): `TransientPurchaseException` gera 3 retries; `SelectorPurchaseException` vai direto para fault.
- `DiskEvidenceStoreTests` / `S3EvidenceStoreTests` (Testcontainers MinIO `minio/minio`).

## Definition of Done

- [ ] `PurchaseOptions` lida de `appsettings` + env; `PriceTolerancePct` default 5.
- [ ] `RedisPurchaseLock` com `SET NX PX`, renovação e release seguro por token.
- [ ] `IEvidenceStore` + `Disk` + `S3`, registrado por configuração; Web serve `/evidence` autenticado.
- [ ] `PurchaseOrchestrator` cobre todos os `catch` acima; sessão sempre liberada em `finally`.
- [ ] MassTransit: `PrefetchCount=1`, `ConcurrentMessageLimit=1`, retry só transitório, DLQ com alerta.
- [ ] `PurchaseCancelRequested` interrompe fluxo em andamento.
- [ ] Testes acima verdes em `dotnet test --filter Category=Purchase`.
- [ ] `docker compose up worker-purchase` sobe com health check verde.

## Riscos e observações

- **Lock por conta antes de saber a conta**: na v1 há 1 conta por plataforma; se o `SessionManager` passar a rotacionar contas, mover a aquisição do lock para dentro de `AcquireAsync` (propriedade `Exclusive = true`).
- **Retry reabre navegador**: cada retry cria novo contexto; o carrinho pode já conter o item da tentativa anterior. 05-04/05-05 fazem "verificar carrinho antes de adicionar" para evitar duplicar quantidade.
- **Timeout vs CAPTCHA humano**: os 15 min incluem o tempo de espera humana (10 min). Se for curto na prática, aumentar `JobTimeout` e `LockTtl` juntos.
- **Trace Playwright em sucesso**: não salvar (tamanho); somente em `Failed`. `Screenshots=true` no tracing já cobre diagnósticos.
- **Evidências contêm PII** (endereço na tela de checkout): bucket privado, URLs servidas pelo Web autenticado; em S3 usar URL pré-assinada com 1 h se o bucket não for público internamente.

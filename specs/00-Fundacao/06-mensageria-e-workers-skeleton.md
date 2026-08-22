# 06 — Mensageria (MassTransit/RabbitMQ), contratos, esqueleto dos Workers e Redis Pub/Sub → SignalR

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | dotnet-core-data + devops-infra |
| Depende de | 00-01, 00-02, 00-03, 00-04 |
| Estimativa | 1,5d |
| Status | done |

## Objetivo

Criar no `ChinaMarket.Core` a configuração única de MassTransit (`MassTransitExtensions`) com as filas `scrape.supplier`, `scrape.marketplace`, `match` e `purchase` (prioridade máxima, prefetch 1), retry e DLQ; definir os contratos de mensagens; colocar os 3 Worker Services no ar consumindo suas filas com um consumer que apenas loga; e implementar o canal de eventos de progresso Workers → Web via Redis Pub/Sub (`IProgressPublisher` genérico) com o `OrderProgressBroadcaster` (BackgroundService no Web) repassando ao `OrderHub`/`ScrapeHub`.

## Contexto (trechos da arquitetura relevantes)

- §1 diagrama: "RabbitMQ — filas: scrape.supplier · scrape.marketplace · match · purchase"; Web publica `PurchaseRequested`, Hangfire publica `ScrapeRequested`; Workers publicam eventos de progresso via Redis backplane.
- §1 "Como os Workers falam com o SignalR sem API": "os workers publicam eventos (`OrderStepChanged`, `ScrapeRunUpdated`) em um canal Redis Pub/Sub e um `BackgroundService` dentro do app Blazor consome e repassa via `IHubContext<OrderHub>`. Escolha inicial: Redis Pub/Sub + `BackgroundService`, ~40 linhas."
- §1.1 Fila: "permite retry, DLQ, priorização (`purchase` tem prioridade máxima)". §7: "Purchase Worker com `prefetch=1`".
- §4.1 sequência: `PurchaseRequested` → worker; `CheckoutApproved` → worker retoma. §6 tabela: `OrderHub` grupo `order:{id}` → `OrderStepChanged(step, status, screenshotUrl)`; `ScrapeHub` → `ScrapeRunUpdated(runId, itemsFound, blocks)`.
- Agente `devops-infra`: "retry + DLQ configurados em um único `MassTransitExtensions.cs` no Core". Agente `dotnet-core-data`: "Mensagens em `Messaging/` como `record` imutáveis".
- Agente `purchase-bot`: canal `orders:progress`.

## Escopo — dentro / fora

**Dentro**
- `Messaging/Contracts/*.cs`, `Messaging/MassTransitExtensions.cs`, `Messaging/RabbitMqOptions.cs`, `Messaging/Queues.cs`.
- `Realtime/IProgressPublisher`, `RedisProgressPublisher`, `RedisProgressSubscriber`, `ProgressChannels`.
- `Program.cs` dos 3 workers + `LoggingScrapeRequestedConsumer`/`LoggingPurchaseRequestedConsumer`.
- `Hubs/OrderHub.cs`, `Hubs/ScrapeHub.cs`, `Realtime/OrderProgressBroadcaster.cs` no Web.
- Registro de `IConnectionMultiplexer` (Redis) no Core.

**Fora**
- Lógica de scraping/compra (fases 01, 02, 05); `MatchRequested` consumer (fase 03 — fila criada, sem consumer); páginas que assinam hubs (fase 04/05).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Contratos — `src/ChinaMarket.Core/Messaging/Contracts/`

```csharp
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>Comando: executar uma varredura. Publicado pelo Hangfire (00-08) ou pela tela de Operações.</summary>
public sealed record ScrapeRequested(
    int ScrapeJobId,
    PlatformCode Platform,
    ScrapeJobType JobType,
    int? CategoryId,
    IReadOnlyList<string> Keywords,
    Guid CorrelationId,
    DateTimeOffset RequestedAt);

/// <summary>Comando: iniciar o pipeline de compra de um pedido já persistido.</summary>
public sealed record PurchaseRequested(Guid OrderId, PlatformCode Platform, DateTimeOffset RequestedAt);

/// <summary>Comando: usuário aprovou o carrinho; worker avança até antes do pagamento.</summary>
public sealed record CheckoutApproved(Guid OrderId, Guid ApprovedBy, DateTimeOffset ApprovedAt);

/// <summary>Comando: usuário reaprovou após PriceChanged ou resolveu CAPTCHA.</summary>
public sealed record PurchaseResumed(Guid OrderId, string? HumanInput, DateTimeOffset At);

/// <summary>Comando: gerar matches para um produto recém-coletado (consumer na fase 03).</summary>
public sealed record MatchRequested(long SupplierProductId, Guid CorrelationId);

// ---- Eventos de progresso (Redis Pub/Sub → SignalR) ----
public sealed record OrderStepChanged(
    Guid OrderId, PurchaseStep Step, EventStatus Status, OrderStatus OrderStatus,
    string? Message, string? ScreenshotUrl, DateTimeOffset OccurredAt);

public sealed record ScrapeRunUpdated(
    long RunId, int ScrapeJobId, PlatformCode Platform, ScrapeRunStatus Status,
    int ItemsFound, int ItemsFailed, int BlocksDetected, DateTimeOffset At);
```

### 2. Filas e opções

`Messaging/Queues.cs`
```csharp
namespace ChinaMarket.Core.Messaging;

public static class Queues
{
    public const string ScrapeSupplier = "scrape.supplier";
    public const string ScrapeMarketplace = "scrape.marketplace";
    public const string Match = "match";
    public const string Purchase = "purchase";
}
```

`Messaging/RabbitMqOptions.cs`
```csharp
public sealed class RabbitMqOptions
{
    public const string Section = "RabbitMq";
    public string Host { get; init; } = "localhost";
    public ushort Port { get; init; } = 5672;
    public string VirtualHost { get; init; } = "/";
    public string Username { get; init; } = "guest";
    public string Password { get; init; } = "guest";
}
```

### 3. `Messaging/MassTransitExtensions.cs` — **único** ponto de configuração

```csharp
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChinaMarket.Core.Messaging;

public static class MassTransitExtensions
{
    /// <param name="registerConsumers">null no Web (só publica); nos workers registra os consumers da sua fila.</param>
    public static IServiceCollection AddChinaMarketMassTransit(
        this IServiceCollection services, IConfiguration cfg,
        Action<IBusRegistrationConfigurator>? registerConsumers)
    {
        services.Configure<RabbitMqOptions>(cfg.GetSection(RabbitMqOptions.Section));
        var opt = cfg.GetSection(RabbitMqOptions.Section).Get<RabbitMqOptions>() ?? new();

        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();
            registerConsumers?.Invoke(x);

            x.UsingRabbitMq((ctx, bus) =>
            {
                bus.Host(opt.Host, opt.Port, opt.VirtualHost, h =>
                {
                    h.Username(opt.Username);
                    h.Password(opt.Password);
                    h.Heartbeat(TimeSpan.FromSeconds(30));
                });

                // Mensagens são publicadas (fan-out por tipo); cada fila abaixo assina seus tipos.
                bus.Message<Contracts.PurchaseRequested>(m => m.SetEntityName("chinamarket.purchase-requested"));
                bus.Message<Contracts.CheckoutApproved>(m => m.SetEntityName("chinamarket.checkout-approved"));
                bus.Message<Contracts.PurchaseResumed>(m => m.SetEntityName("chinamarket.purchase-resumed"));
                bus.Message<Contracts.ScrapeRequested>(m => m.SetEntityName("chinamarket.scrape-requested"));
                bus.Message<Contracts.MatchRequested>(m => m.SetEntityName("chinamarket.match-requested"));

                bus.UseMessageRetry(r => r.Exponential(3, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5)));
                bus.UseDelayedRedelivery(r => r.Intervals(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)));
                bus.UseInMemoryOutbox(ctx);

                // Os endpoints de recepção só são criados no processo que registrou consumers.
                bus.ConfigureEndpoints(ctx);
            });
        });
        return services;
    }

    // ---- Definições por fila (usadas pelos workers via ConsumerDefinition) ----
    public static void ConfigureScrapeSupplierQueue(IReceiveEndpointConfigurator e) => ConfigureScrape(e);
    public static void ConfigureScrapeMarketplaceQueue(IReceiveEndpointConfigurator e) => ConfigureScrape(e);

    private static void ConfigureScrape(IReceiveEndpointConfigurator e)
    {
        e.PrefetchCount = 1;
        e.ConcurrentMessageLimit = 1;
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)));
        // Falha após retries → fila *_error (DLQ nativa do MassTransit). Falha de deserialização → *_skipped.
        if (e is IRabbitMqReceiveEndpointConfigurator r)
        {
            r.SetQuorumQueue();
            r.SetQueueArgument("x-message-ttl", (int)TimeSpan.FromHours(12).TotalMilliseconds);
        }
    }

    public static void ConfigurePurchaseQueue(IReceiveEndpointConfigurator e)
    {
        e.PrefetchCount = 1;                  // §7: Purchase Worker com prefetch=1
        e.ConcurrentMessageLimit = 1;
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));
        if (e is IRabbitMqReceiveEndpointConfigurator r)
        {
            r.EnablePriority(10);              // x-max-priority = 10 → mensagens com prioridade 10 passam na frente
            r.SetQueueArgument("x-message-ttl", (int)TimeSpan.FromMinutes(30).TotalMilliseconds);
        }
    }

    public static void ConfigureMatchQueue(IReceiveEndpointConfigurator e)
    {
        e.PrefetchCount = 8;
        e.ConcurrentMessageLimit = 4;
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)));
    }
}
```

Ao publicar compra, o Web usa prioridade: `await bus.Publish(new PurchaseRequested(...), p => p.SetPriority(10), ct);`.

### 4. Consumers placeholder nos Workers

`src/ChinaMarket.Worker.Supplier/Consumers/ScrapeRequestedConsumer.cs`
```csharp
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using MassTransit;

namespace ChinaMarket.Worker.Supplier.Consumers;

public sealed class ScrapeRequestedConsumer(ILogger<ScrapeRequestedConsumer> log) : IConsumer<ScrapeRequested>
{
    public Task Consume(ConsumeContext<ScrapeRequested> ctx)
    {
        var m = ctx.Message;
        log.LogInformation("[placeholder] ScrapeRequested recebido: job={JobId} platform={Platform} type={Type} corr={Corr}",
            m.ScrapeJobId, m.Platform, m.JobType, m.CorrelationId);
        return Task.CompletedTask;
    }
}

public sealed class ScrapeRequestedConsumerDefinition : ConsumerDefinition<ScrapeRequestedConsumer>
{
    public ScrapeRequestedConsumerDefinition() => EndpointName = Queues.ScrapeSupplier;
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator e,
        IConsumerConfigurator<ScrapeRequestedConsumer> c, IRegistrationContext ctx)
        => MassTransitExtensions.ConfigureScrapeSupplierQueue(e);
}
```
Marketplace: idem com `EndpointName = Queues.ScrapeMarketplace` e filtro `ctx.Message.Platform is MercadoLivre or Shopee` (na fase 02 vira `IConsumer` com `ConsumerDefinition` + filtro de roteamento por header `platform-role`). Purchase: `PurchaseRequestedConsumer`, `CheckoutApprovedConsumer`, `PurchaseResumedConsumer` todos em `Queues.Purchase` usando `ConfigurePurchaseQueue`.

> **Roteamento supplier × marketplace**: os dois consumers recebem `ScrapeRequested`. Até a fase 01/02, cada worker descarta (`return`) mensagens cuja `Platform` não é sua. Alternativa definitiva (fase 01): tipos distintos `SupplierScrapeRequested`/`MarketplaceScrapeRequested` herdando de uma interface `IScrapeRequested`.

### 5. `Program.cs` de um Worker (Supplier; os outros são idênticos trocando namespace/consumers)

```csharp
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Worker.Supplier.Consumers;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog((sp, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "ChinaMarket.Worker.Supplier"));

var pgCs = builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres ausente");
builder.Services.AddChinaMarketData(pgCs);
builder.Services.AddChinaMarketRedis(builder.Configuration);
builder.Services.AddChinaMarketMassTransit(builder.Configuration, x =>
{
    x.AddConsumer<ScrapeRequestedConsumer, ScrapeRequestedConsumerDefinition>();
});

var host = builder.Build();
await host.RunAsync();
```

Remover o `Worker.cs` gerado pelo template. `appsettings.json` do worker: mesma estrutura do Web (`ConnectionStrings`, `RabbitMq`, `Serilog`).

### 6. Redis e Pub/Sub genérico — `src/ChinaMarket.Core/Realtime/`

`RedisExtensions.cs`
```csharp
public static IServiceCollection AddChinaMarketRedis(this IServiceCollection services, IConfiguration cfg)
{
    var cs = cfg.GetConnectionString("Redis") ?? "localhost:6379,abortConnect=false";
    services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(cs));
    services.AddSingleton<IProgressPublisher, RedisProgressPublisher>();
    services.AddSingleton<IProgressSubscriber, RedisProgressSubscriber>();
    return services;
}
```

`ProgressChannels.cs`
```csharp
public static class ProgressChannels
{
    public const string Orders = "orders:progress";
    public const string Scrapes = "scrapes:progress";
}
```

`IProgressPublisher.cs` / `RedisProgressPublisher.cs`
```csharp
public interface IProgressPublisher
{
    Task PublishAsync<T>(string channel, T message, CancellationToken ct = default) where T : class;
}

public interface IProgressSubscriber
{
    Task SubscribeAsync<T>(string channel, Func<T, CancellationToken, Task> handler, CancellationToken ct) where T : class;
}

public sealed class RedisProgressPublisher(IConnectionMultiplexer redis, ILogger<RedisProgressPublisher> log) : IProgressPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    public async Task PublishAsync<T>(string channel, T message, CancellationToken ct = default) where T : class
    {
        var payload = JsonSerializer.Serialize(message, Json);
        var receivers = await redis.GetSubscriber().PublishAsync(RedisChannel.Literal(channel), payload);
        log.LogDebug("Pub {Channel} {Type} → {Receivers} assinantes", channel, typeof(T).Name, receivers);
    }
}

public sealed class RedisProgressSubscriber(IConnectionMultiplexer redis, ILogger<RedisProgressSubscriber> log) : IProgressSubscriber
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    public async Task SubscribeAsync<T>(string channel, Func<T, CancellationToken, Task> handler, CancellationToken ct) where T : class
    {
        var queue = await redis.GetSubscriber().SubscribeAsync(RedisChannel.Literal(channel));
        queue.OnMessage(async msg =>
        {
            try
            {
                var value = JsonSerializer.Deserialize<T>(msg.Message.ToString(), Json);
                if (value is not null) await handler(value, ct);
            }
            catch (Exception ex) { log.LogError(ex, "Falha ao processar mensagem de {Channel}", channel); }
        });
        ct.Register(() => queue.Unsubscribe());
    }
}
```

### 7. Hubs e broadcaster no Web

`src/ChinaMarket.Web/Hubs/OrderHub.cs`
```csharp
[Authorize]
public sealed class OrderHub : Hub
{
    public static string Group(Guid orderId) => $"order:{orderId}";
    public Task Subscribe(Guid orderId) => Groups.AddToGroupAsync(Context.ConnectionId, Group(orderId));
    public Task Unsubscribe(Guid orderId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(orderId));
}

[Authorize]
public sealed class ScrapeHub : Hub;
```

`src/ChinaMarket.Web/Realtime/OrderProgressBroadcaster.cs`
```csharp
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Web.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace ChinaMarket.Web.Realtime;

/// <summary>Consome Redis Pub/Sub e repassa ao SignalR e a assinantes in-process (componentes Blazor).</summary>
public sealed class OrderProgressBroadcaster(
    IProgressSubscriber subscriber,
    IHubContext<OrderHub> orderHub,
    IHubContext<ScrapeHub> scrapeHub,
    ILogger<OrderProgressBroadcaster> log) : BackgroundService
{
    public event Func<OrderStepChanged, Task>? OrderStepChanged;
    public event Func<ScrapeRunUpdated, Task>? ScrapeRunUpdated;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await subscriber.SubscribeAsync<OrderStepChanged>(ProgressChannels.Orders, async (e, token) =>
        {
            await orderHub.Clients.Group(OrderHub.Group(e.OrderId)).SendAsync("OrderStepChanged", e, token);
            if (OrderStepChanged is { } handlers)
                foreach (var h in handlers.GetInvocationList().Cast<Func<OrderStepChanged, Task>>())
                    await SafeInvoke(() => h(e));
        }, ct);

        await subscriber.SubscribeAsync<ScrapeRunUpdated>(ProgressChannels.Scrapes, async (e, token) =>
        {
            await scrapeHub.Clients.All.SendAsync("ScrapeRunUpdated", e, token);
            if (ScrapeRunUpdated is { } handlers)
                foreach (var h in handlers.GetInvocationList().Cast<Func<ScrapeRunUpdated, Task>>())
                    await SafeInvoke(() => h(e));
        }, ct);

        log.LogInformation("OrderProgressBroadcaster assinando {A} e {B}", ProgressChannels.Orders, ProgressChannels.Scrapes);
        await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    private async Task SafeInvoke(Func<Task> f)
    {
        try { await f(); } catch (Exception ex) { log.LogWarning(ex, "Assinante in-process lançou exceção"); }
    }
}
```

Registro no `Program.cs` do Web:
```csharp
builder.Services.AddChinaMarketRedis(cfg);
builder.Services.AddSingleton<OrderProgressBroadcaster>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OrderProgressBroadcaster>());
// ...
app.MapHub<OrderHub>("/hubs/orders");
app.MapHub<ScrapeHub>("/hubs/scrapes");
```
Componentes Blazor (fase 05) injetam `OrderProgressBroadcaster` e assinam o evento C# (sem `HubConnection`), chamando `InvokeAsync(StateHasChanged)`.

### 8. Comando de diagnóstico na tela de Operações (placeholder útil)

Botão "Testar fila" em `/operacoes` (apenas Admin) que publica um `ScrapeRequested` com `JobType = SmokeTest` e um `OrderStepChanged` fake no Redis — permite validar o caminho ponta a ponta sem scraper.

## Critérios de aceite (Given/When/Then)

1. **Given** infra no ar, **When** os 3 workers sobem, **Then** o painel RabbitMQ mostra as filas `scrape.supplier`, `scrape.marketplace`, `purchase` (e `purchase_error`, `scrape.supplier_error` etc. após primeira falha) com 1 consumer cada; `purchase` tem argumento `x-max-priority=10`.
2. **Given** Web publica `PurchaseRequested` com prioridade 10, **When** o Worker.Purchase consome, **Then** loga a mensagem com o `OrderId` em ≤ 2 s.
3. **Given** consumer lança exceção 3 vezes, **When** esgotam as tentativas, **Then** a mensagem vai para `purchase_error` (DLQ) e o worker continua vivo.
4. **Given** Worker publica `OrderStepChanged` em `orders:progress`, **When** um cliente SignalR está no grupo `order:{id}`, **Then** recebe `OrderStepChanged` com o mesmo payload; **And** o evento C# do broadcaster também dispara.
5. **Given** RabbitMQ indisponível na subida, **When** worker inicia, **Then** MassTransit reconecta automaticamente quando o broker volta (sem crash).
6. **Given** `grep -rn "UsingRabbitMq" src/`, **Then** única ocorrência em `MassTransitExtensions.cs`.

## Testes

- `tests/ChinaMarket.UnitTests/Messaging/MassTransitTopologyTests.cs` com **MassTransit TestHarness** in-memory (`[Trait("Category","Messaging")]`):

```csharp
[Fact]
public async Task ScrapeRequested_e_consumido_pelo_placeholder()
{
    await using var provider = new ServiceCollection()
        .AddLogging()
        .AddMassTransitTestHarness(x => x.AddConsumer<ScrapeRequestedConsumer>())
        .BuildServiceProvider(true);
    var harness = provider.GetRequiredService<ITestHarness>();
    await harness.Start();

    await harness.Bus.Publish(new ScrapeRequested(1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, null, [], Guid.NewGuid(), DateTimeOffset.UtcNow));

    (await harness.Consumed.Any<ScrapeRequested>()).Should().BeTrue();
    (await harness.GetConsumerHarness<ScrapeRequestedConsumer>().Consumed.Any<ScrapeRequested>()).Should().BeTrue();
}
```
- `RedisProgressRoundTripTests` com `Testcontainers.Redis`: publica `OrderStepChanged`, assina e compara com FluentAssertions (`BeEquivalentTo`).
- `ContractsSerializationTests`: cada record serializa/deserializa com `System.Text.Json` preservando enums como string.
- Teste de integração com `Testcontainers.RabbitMq` (`[Trait("Category","Integration")]`): valida `x-max-priority` na fila `purchase` via API de management (`GET /api/queues/%2F/purchase`).

## Definition of Done (checklist)

- [ ] 7 contratos em `Messaging/Contracts/` como `sealed record`
- [ ] `MassTransitExtensions.AddChinaMarketMassTransit` único; filas com prefetch, retry, redelivery, DLQ; `purchase` com prioridade
- [ ] `Queues`, `RabbitMqOptions`, `ProgressChannels` no Core
- [ ] 3 workers sobem, consomem e logam; `Worker.cs` do template removido
- [ ] `IProgressPublisher`/`IProgressSubscriber` Redis com JSON (enums string)
- [ ] `OrderHub`, `ScrapeHub`, `OrderProgressBroadcaster` registrados e mapeados no Web
- [ ] Botão "Testar fila" em `/operacoes` funcionando ponta a ponta
- [ ] Testes `Category=Messaging` verdes; integração com Testcontainers opcional no CI

## Riscos e observações

- **Fan-out de `ScrapeRequested`** para duas filas: até a fase 01/02 os workers descartam o que não é seu; isso gera tráfego duplicado mas é inofensivo. Resolver com tipos distintos assim que existirem scrapers reais.
- **`UseInMemoryOutbox`** evita publicar eventos se o `SaveChanges` falhar, mas não é transacional de verdade; para `PurchaseRequested` a fase 05 deve avaliar o **EF Outbox** do MassTransit (`AddEntityFrameworkOutbox<AppDbContext>`), que exige tabelas extras (migration).
- **Redis Pub/Sub não persiste**: se o Web estiver fora do ar, eventos se perdem. Aceitável porque `purchase_event` no banco é a fonte de verdade; a página de pedido recarrega a timeline do banco ao abrir.
- **Quorum queues** não suportam `x-max-priority`; por isso `purchase` é fila clássica com prioridade e as de scrape são quorum. Documentar no README.
- **Mensagens com `IReadOnlyList<string>`**: MassTransit serializa como array JSON; evitar tipos `JsonDocument` em contratos.

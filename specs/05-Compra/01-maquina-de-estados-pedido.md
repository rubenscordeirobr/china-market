# 01 — Máquina de Estados do Pedido (`OrderStateMachine`)

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot |
| Depende de | 00-02 (AppDbContext + entidades), 00-04 (MassTransit/RabbitMQ), 04-05 (página `/pedidos/{id}` com SignalR) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Centralizar em `ChinaMarket.Core` a única fonte de verdade sobre **quais transições de status de `purchase_order` são permitidas**, de forma que Web (`OrderService`) e Worker (`PurchaseConsumer`) nunca gravem um status inválido. Toda transição gera um `purchase_event` auditável na mesma transação. Transição proibida lança `InvalidOrderTransitionException` e **não altera o banco**.

## Contexto (arquitetura)

- §4.2 define o diagrama de estados: `Created → Queued → Running → {AwaitingHuman, PriceChanged, AddedToCart, Failed}`; `AddedToCart → CheckoutApproved → AwaitingPayment → Completed`; `Failed → Queued` (retry manual); `PriceChanged/AddedToCart → Cancelled`.
- §4.3 (Regras de segurança): idempotência por status, human-in-the-loop (o bot nunca conclui pagamento), timeout 15 min → `Failed` com motivo.
- §2.2: `purchase_order.status VARCHAR(30)` e `purchase_event(step, status ok|warn|error, message, screenshot_url, payload)`.
- §4.1 (passos 13–14 e 31–38): Worker e OrderService são os dois escritores de status; ambos devem passar pela máquina.

Ajustes ao diagrama de §4.2 (decisões deste spec, documentadas aqui para não divergir depois):
1. `AwaitingHuman → Failed` e `AwaitingHuman → Cancelled` são permitidas (CAPTCHA nunca resolvido / timeout / desistência).
2. `CheckoutApproved → Running` é a retomada pelo worker (o passo 33 de §4.1); `Running → AwaitingPayment` ocorre ao parar antes do pagamento. Portanto `CheckoutApproved → AwaitingPayment` do diagrama vira `CheckoutApproved → Running → AwaitingPayment`. Mantemos também o atalho direto `CheckoutApproved → AwaitingPayment` para o Rakumart (cotação liberada sem novo passo de navegação).
3. `AwaitingPayment → Cancelled` permitida (usuário desistiu antes de pagar).
4. `Created → Cancelled` e `Queued → Cancelled` permitidas (cancelamento antes do worker pegar).

## Escopo

**Dentro**
- `OrderStatus` enum, `OrderStateMachine` (estático, puro, sem I/O), `InvalidOrderTransitionException`.
- `OrderService.TransitionAsync` (Web) e extensão equivalente usada pelo worker (`IOrderTransitioner` em Core).
- Persistência de `purchase_event` na mesma transação da mudança de status, com concorrência otimista por `xmin`.
- Testes unitários exaustivos (matriz N×N).

**Fora**
- Consumer MassTransit, locks, Playwright (specs 05-02 em diante).
- UI (05-07).

## Tarefas

### 1. Enum e exceção — `src/ChinaMarket.Core/Orders/OrderStatus.cs`

```csharp
namespace ChinaMarket.Core.Orders;

public enum OrderStatus
{
    Created, Queued, Running, AwaitingHuman, PriceChanged, AddedToCart,
    CheckoutApproved, AwaitingPayment, Completed, Failed, Cancelled
}

public sealed class InvalidOrderTransitionException(Guid orderId, OrderStatus from, OrderStatus to)
    : Exception($"Pedido {orderId}: transição {from} → {to} não permitida.")
{
    public Guid OrderId { get; } = orderId;
    public OrderStatus From { get; } = from;
    public OrderStatus To { get; } = to;
}
```

A coluna `purchase_order.status` continua `VARCHAR(30)`; configure no `AppDbContext`: `b.Property(p => p.Status).HasConversion<string>().HasMaxLength(30)`. Adicione `b.Property(p => p.Version).IsRowVersion()` mapeado para `xmin` (`.HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken()`). Gere migration `Phase5_OrderStatusEnum`.

### 2. Máquina de estados — `src/ChinaMarket.Core/Orders/OrderStateMachine.cs`

```csharp
namespace ChinaMarket.Core.Orders;

public static class OrderStateMachine
{
    private static readonly IReadOnlyDictionary<OrderStatus, OrderStatus[]> Allowed =
        new Dictionary<OrderStatus, OrderStatus[]>
        {
            [OrderStatus.Created]          = [OrderStatus.Queued, OrderStatus.Cancelled],
            [OrderStatus.Queued]           = [OrderStatus.Running, OrderStatus.Cancelled],
            [OrderStatus.Running]          = [OrderStatus.AwaitingHuman, OrderStatus.PriceChanged, OrderStatus.AddedToCart,
                                              OrderStatus.AwaitingPayment, OrderStatus.Failed, OrderStatus.Cancelled],
            [OrderStatus.AwaitingHuman]    = [OrderStatus.Running, OrderStatus.Failed, OrderStatus.Cancelled],
            [OrderStatus.PriceChanged]     = [OrderStatus.Running, OrderStatus.Cancelled],
            [OrderStatus.AddedToCart]      = [OrderStatus.CheckoutApproved, OrderStatus.Cancelled],
            [OrderStatus.CheckoutApproved] = [OrderStatus.Running, OrderStatus.AwaitingPayment, OrderStatus.Cancelled],
            [OrderStatus.AwaitingPayment]  = [OrderStatus.Completed, OrderStatus.Cancelled],
            [OrderStatus.Failed]           = [OrderStatus.Queued, OrderStatus.Cancelled],
            [OrderStatus.Completed]        = [],
            [OrderStatus.Cancelled]        = [],
        };

    public static bool CanTransition(OrderStatus from, OrderStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static void EnsureTransition(Guid orderId, OrderStatus from, OrderStatus to)
    {
        if (!CanTransition(from, to)) throw new InvalidOrderTransitionException(orderId, from, to);
    }

    public static bool IsTerminal(OrderStatus s) => s is OrderStatus.Completed or OrderStatus.Cancelled;

    /// Estados em que o worker NÃO deve processar PurchaseRequested (idempotência — spec 05-02).
    public static bool IsWorkerProcessable(OrderStatus s) => s is OrderStatus.Created or OrderStatus.Queued;

    /// Estados que exigem ação humana no dashboard (badge/notificação — spec 05-07).
    public static bool RequiresHuman(OrderStatus s) =>
        s is OrderStatus.AwaitingHuman or OrderStatus.PriceChanged or OrderStatus.AddedToCart or OrderStatus.AwaitingPayment;

    public static IEnumerable<OrderStatus> TargetsOf(OrderStatus from) => Allowed[from];
}
```

### 3. Método de domínio na entidade — `src/ChinaMarket.Core/Entities/PurchaseOrder.cs`

```csharp
public PurchaseEvent Transition(OrderStatus to, string step, string message,
                                string? screenshotUrl = null, object? payload = null, EventLevel level = EventLevel.Ok)
{
    OrderStateMachine.EnsureTransition(Id, Status, to);
    Status = to;
    UpdatedAt = DateTimeOffset.UtcNow;
    var ev = new PurchaseEvent
    {
        PurchaseOrderId = Id, Step = step, Status = level.ToString().ToLowerInvariant(),
        Message = message, ScreenshotUrl = screenshotUrl,
        Payload = payload is null ? null : JsonSerializer.SerializeToDocument(payload), OccurredAt = UpdatedAt
    };
    Events.Add(ev);
    return ev;
}

public PurchaseEvent AddEvent(string step, string message, string? screenshotUrl = null,
                              object? payload = null, EventLevel level = EventLevel.Ok) { /* igual, sem mudar Status */ }
```

`EventLevel { Ok, Warn, Error }` em `Core/Orders/EventLevel.cs`. O `step` usa as constantes de `OrderSteps` (`Queued, SessionAcquired, LoggedIn, CaptchaDetected, CaptchaResolved, ProductOpened, VariantSelected, QtySet, AddedToCart, CartVerified, PriceMismatch, AwaitingApproval, CheckoutStarted, AwaitingPayment, QuoteSent, QuoteReleased, Completed, Cancelled, Failed`). Criar `Core/Orders/OrderSteps.cs` com `public const string`.

### 4. Transicionador compartilhado — `src/ChinaMarket.Core/Orders/IOrderTransitioner.cs`

Web e Worker gravam status pelo mesmo componente (registrado em ambos os hosts):

```csharp
public interface IOrderTransitioner
{
    Task<PurchaseEvent> TransitionAsync(Guid orderId, OrderStatus to, string step, string message,
        string? screenshotUrl = null, object? payload = null, EventLevel level = EventLevel.Ok, CancellationToken ct = default);
    Task<PurchaseEvent> AppendEventAsync(Guid orderId, string step, string message,
        string? screenshotUrl = null, object? payload = null, EventLevel level = EventLevel.Ok, CancellationToken ct = default);
}

public sealed class OrderTransitioner(IDbContextFactory<AppDbContext> factory, IProgressPublisher progress,
                                      ILogger<OrderTransitioner> log) : IOrderTransitioner
{
    public async Task<PurchaseEvent> TransitionAsync(Guid orderId, OrderStatus to, string step, string message,
        string? screenshotUrl, object? payload, EventLevel level, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var order = await db.PurchaseOrders.FirstAsync(p => p.Id == orderId, ct);
        var from = order.Status;
        var ev = order.Transition(to, step, message, screenshotUrl, payload, level);   // lança se inválido
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {   // outro processo mudou o status entre o SELECT e o UPDATE: reavalia a partir do banco
            await db.Entry(order).ReloadAsync(ct);
            throw new InvalidOrderTransitionException(orderId, order.Status, to);
        }
        log.LogInformation("Pedido {OrderId}: {From} → {To} ({Step})", orderId, from, to, step);
        await progress.PublishAsync(new OrderStepChanged(orderId, step, to.ToString(), level.ToString(), message, screenshotUrl, ev.OccurredAt), ct);
        return ev;
    }
}
```

`IProgressPublisher` já existe desde a Fase 4 (Redis Pub/Sub canal `orders:progress`); se ainda não aceitar o contrato `OrderStepChanged(Guid OrderId, string Step, string Status, string Level, string? Message, string? ScreenshotUrl, DateTimeOffset At)`, atualize o record em `Core/Messages/OrderStepChanged.cs` — a página `/pedidos/{id}` já assina este canal.

### 5. `OrderService` (Web) usa o transicionador

`src/ChinaMarket.Web/Services/OrderService.cs`: `CreateAsync` passa a gravar o pedido já como `Created` e, após o `Publish(PurchaseRequested)`, chama `transitioner.TransitionAsync(id, OrderStatus.Queued, OrderSteps.Queued, "Publicado na fila purchase")`. Se o `Publish` falhar, o pedido fica em `Created` e um botão "Reenfileirar" (05-07) permite `Created → Queued` de novo. Métodos `ApproveCheckoutAsync`, `CancelAsync`, `ReapprovePriceAsync`, `ResolveCaptchaAsync`, `MarkPaidAsync`, `RetryAsync` são especificados em 05-06/05-07 mas **todos** chamam `TransitionAsync`; nenhum escreve `order.Status =` diretamente. Adicionar teste de arquitetura (Tarefa 6) que garante isso.

### 6. Registro de DI

- `ChinaMarket.Web/Program.cs` e `ChinaMarket.Worker.Purchase/Program.cs`: `services.AddScoped<IOrderTransitioner, OrderTransitioner>()`.
- `tests/ChinaMarket.UnitTests/Purchase/ArchitectureTests.cs`: usa `NetArchTest.Rules` para falhar se alguma classe fora de `ChinaMarket.Core.Entities` fizer *set* em `PurchaseOrder.Status` (propriedade com `private set` + `internal` para testes já resolve em compile-time; o teste garante que ninguém torne-a pública depois).

## Critérios de aceite

- **Given** pedido em `Running`, **When** `TransitionAsync(AddedToCart)`, **Then** status muda, 1 `purchase_event` com `step=AddedToCart` é inserido na mesma transação e `OrderStepChanged` é publicado.
- **Given** pedido em `AddedToCart`, **When** `TransitionAsync(Completed)`, **Then** lança `InvalidOrderTransitionException` com `From=AddedToCart, To=Completed` e nenhuma linha é gravada em `purchase_order` nem `purchase_event`.
- **Given** pedido em `Completed` ou `Cancelled`, **When** qualquer transição, **Then** exceção (estados terminais).
- **Given** dois processos leem o pedido em `Running` e o primeiro grava `AddedToCart`, **When** o segundo tenta `Failed`, **Then** `DbUpdateConcurrencyException` é convertida em `InvalidOrderTransitionException(From=AddedToCart)`.
- **Given** `Failed`, **When** `Queued` (retry manual), **Then** permitido; `Failed → Running` direto **não** é permitido.
- **Given** qualquer `OrderStatus`, **When** `IsWorkerProcessable`, **Then** só `Created` e `Queued` retornam `true`.

## Testes

`tests/ChinaMarket.UnitTests/Purchase/OrderStateMachineTests.cs` (`[Trait("Category","Purchase")]`):

```csharp
public static IEnumerable<object[]> FullMatrix() =>
    from f in Enum.GetValues<OrderStatus>() from t in Enum.GetValues<OrderStatus>() select new object[] { f, t };

private static readonly HashSet<(OrderStatus, OrderStatus)> Expected = new()
{
    (Created, Queued), (Created, Cancelled), (Queued, Running), (Queued, Cancelled),
    (Running, AwaitingHuman), (Running, PriceChanged), (Running, AddedToCart), (Running, AwaitingPayment), (Running, Failed), (Running, Cancelled),
    (AwaitingHuman, Running), (AwaitingHuman, Failed), (AwaitingHuman, Cancelled),
    (PriceChanged, Running), (PriceChanged, Cancelled),
    (AddedToCart, CheckoutApproved), (AddedToCart, Cancelled),
    (CheckoutApproved, Running), (CheckoutApproved, AwaitingPayment), (CheckoutApproved, Cancelled),
    (AwaitingPayment, Completed), (AwaitingPayment, Cancelled),
    (Failed, Queued), (Failed, Cancelled),
};

[Theory, MemberData(nameof(FullMatrix))]
public void Matrix_matches_architecture_diagram(OrderStatus from, OrderStatus to) =>
    OrderStateMachine.CanTransition(from, to).Should().Be(Expected.Contains((from, to)), $"{from}→{to}");

[Fact] public void Expected_set_has_24_edges() => Expected.Should().HaveCount(24);
[Fact] public void Terminal_states_have_no_targets() { foreach (var s in new[]{Completed, Cancelled}) OrderStateMachine.TargetsOf(s).Should().BeEmpty(); }
[Fact] public void No_state_reaches_Completed_except_AwaitingPayment() =>
    Enum.GetValues<OrderStatus>().Where(s => OrderStateMachine.CanTransition(s, Completed)).Should().Equal(AwaitingPayment);
[Fact] public void Every_non_terminal_state_can_reach_Cancelled_or_Failed() { /* garante saída de emergência */ }
```

`PurchaseOrderTransitionTests.cs`: `Transition` adiciona evento, atualiza `UpdatedAt`, serializa `payload`; transição inválida não altera `Status` nem `Events`.

`OrderTransitionerTests.cs` (Testcontainers Postgres, `[Trait("Category","Purchase")]`): persistência atômica, concorrência via `xmin`, publicação em `IProgressPublisher` fake (NSubstitute) chamada exatamente 1 vez.

## Definition of Done

- [ ] `OrderStatus`, `OrderStateMachine`, `InvalidOrderTransitionException`, `OrderSteps`, `EventLevel` em `ChinaMarket.Core/Orders/`.
- [ ] `PurchaseOrder.Transition` / `AddEvent` com `Status { get; private set; }`.
- [ ] Migration `Phase5_OrderStatusEnum` (conversão string + `xmin` concurrency token) aplicada no compose.
- [ ] `IOrderTransitioner` registrado em Web e Worker.Purchase; `OrderService.CreateAsync` transiciona para `Queued` após publicar.
- [ ] Teste de matriz 11×11 = 121 casos verde; teste de arquitetura verde.
- [ ] `dotnet test tests/ChinaMarket.UnitTests --filter Category=Purchase` verde.
- [ ] Diagrama §4.2 de `docs/arquitetura.md` atualizado com as 4 arestas novas (PR separado, pequeno).

## Riscos e observações

- **Deriva entre diagrama e código**: o teste `Expected_set_has_24_edges` é proposital para forçar revisão consciente ao adicionar arestas.
- **`xmin` no Npgsql**: exige `Npgsql.EntityFrameworkCore.PostgreSQL` ≥ 8; em SQLite (testes rápidos) o token não funciona — por isso testes do transicionador usam Postgres real.
- **Evento sem transição**: passos intermediários (ProductOpened, QtySet) usam `AppendEventAsync` e não mudam status; a página mostra-os na timeline normalmente.
- **Publicação após commit**: se o Redis estiver fora, a transição já está no banco; o `OrderTransitioner` apenas loga `Warning` (a página tem fallback de polling a cada 10 s — spec 05-07).

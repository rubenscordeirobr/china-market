# 04-05 — Página de Detalhe do Pedido com Timeline em tempo real (`/pedidos/{id}`)

| Campo | Valor |
|---|---|
| Fase | 04 — Dashboard |
| Agente | blazor-mudblazor-ui |
| Depende de | 04-04 (`OrderStatusChip`, `OrderService`), 04-01 (tema), 00-* (`OrderStepChanged` em `ChinaMarket.Core/Messaging`, Redis) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Página do pedido com `MudStepper` do estado atual, `MudTimeline` dos `purchase_event` (com screenshot em lightbox), atualização em tempo real via `OrderProgressBroadcaster` (evento C# em processo alimentado por Redis Pub/Sub), e botões **Aprovar checkout**, **Cancelar** e **Resolver CAPTCHA** — renderizados e ligados aos métodos do `OrderService`, porém **desabilitados** até a Fase 5 ligar o worker (`Purchase:WorkerEnabled=false`). Define o padrão de assinatura de eventos com `InvokeAsync(StateHasChanged)` e `IAsyncDisposable` que as páginas de Operações (04-06) e Home (04-07) reutilizam.

## Contexto (trechos da arquitetura relevantes)

- §1 "Como os Workers falam com o SignalR sem API": workers publicam `OrderStepChanged` em canal Redis Pub/Sub; um `BackgroundService` no app Blazor consome e repassa. §6.1: "a página de pedido pode simplesmente assinar o evento do `BackgroundService` que consome o Redis Pub/Sub e chamar `InvokeAsync(StateHasChanged)`".
- §6 tela 4: "timeline com eventos e screenshots em tempo real; botões Aprovar checkout, Cancelar, Resolver CAPTCHA". §6.1 mapa: `MudTimeline`, `MudImage` em `MudDialog` (lightbox), `MudStepper`, `MudAlert` para `PriceChanged`/`AwaitingHuman`.
- §4.2 máquina de estados e §4.3 human-in-the-loop: "Dois pontos de aprovação: após carrinho e antes do pagamento".
- §2.2 `purchase_event(step, status ok|warn|error, message, screenshot_url, payload, occurred_at)`.
- Agente `blazor-mudblazor-ui`: "Páginas que exibem progresso assinam eventos do `OrderProgressBroadcaster` e chamam `InvokeAsync(StateHasChanged)`; implemente `IAsyncDisposable` e cancele assinaturas."

## Escopo

**Dentro**
- `Services/Realtime/OrderProgressBroadcaster.cs` (singleton, evento C#) e `Services/Realtime/RedisProgressListener.cs` (`BackgroundService` que assina o canal `chinamarket:order-progress` e repassa).
- `OrderService.GetDetailAsync(id)`, `GetTimelineAsync(id)`; `ApproveCheckoutAsync`, `CancelAsync`, `ResolveCaptchaAsync` (transições de estado + `purchase_event` + publish condicionado à flag).
- `Components/Pages/OrderDetail.razor`, `Components/Dialogs/ScreenshotDialog.razor`, `Components/Dialogs/CaptchaDialog.razor`.
- `PurchaseOptions { PublishEnabled, WorkerEnabled }` em `appsettings`.

**Fora**
- Worker de compra e publicação real dos eventos (Fase 5) — aqui apenas um comando de desenvolvimento `dotnet run -- --simulate-order {id}` opcional para testar o canal.
- noVNC embutido.
- SignalR Hub (`OrderHub`) com cliente JS — desnecessário no Blazor Server; fica como extensão futura.

## Tarefas

### 1. Broadcaster e listener Redis — `Services/Realtime/`

```csharp
// ChinaMarket.Core/Messaging/OrderStepChanged.cs (já existe da Fase 0; referência)
public sealed record OrderStepChanged(Guid OrderId, string Step, string Status, string? Message, string? ScreenshotUrl, DateTimeOffset OccurredAt, string? NewOrderStatus);

// Services/Realtime/OrderProgressBroadcaster.cs
public sealed class OrderProgressBroadcaster
{
    public event Func<OrderStepChanged, Task>? StepChanged;

    public async Task PublishAsync(OrderStepChanged evt)
    {
        var handlers = StepChanged;                 // snapshot: assinantes podem sair durante a iteração
        if (handlers is null) return;
        foreach (var h in handlers.GetInvocationList().Cast<Func<OrderStepChanged, Task>>())
        {
            try { await h(evt); }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or TaskCanceledException)
            { /* circuito já encerrado — ignorar */ }
        }
    }
}

// Services/Realtime/RedisProgressListener.cs
public sealed class RedisProgressListener(IConnectionMultiplexer redis, OrderProgressBroadcaster broadcaster, ILogger<RedisProgressListener> log) : BackgroundService
{
    public const string Channel = "chinamarket:order-progress";
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sub = redis.GetSubscriber();
        var queue = await sub.SubscribeAsync(RedisChannel.Literal(Channel));
        queue.OnMessage(async msg =>
        {
            try
            {
                var evt = JsonSerializer.Deserialize<OrderStepChanged>(msg.Message!, JsonDefaults.Web);
                if (evt is not null) await broadcaster.PublishAsync(evt);
            }
            catch (Exception ex) { log.LogWarning(ex, "Evento de progresso inválido: {Payload}", msg.Message); }
        });
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        finally { await queue.UnsubscribeAsync(); }
    }
}
```

`Program.cs`: `AddSingleton<OrderProgressBroadcaster>()`, `AddHostedService<RedisProgressListener>()`, `AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(cfg))` (já existe da Fase 0 para câmbio/locks).

### 2. `OrderService` — detalhe, timeline e ações

```csharp
public sealed record OrderDetailDto(Guid Id, string Status, string Platform, string SupplierTitle, string SupplierUrl, string? ImageUrl,
    long OpportunityId, long SupplierProductId, int RequestedQty, decimal EstTotalBrl, decimal FxRateLocked, string Currency,
    string UserEmail, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record OrderEventDto(long Id, string Step, string Status, string? Message, string? ScreenshotUrl, string? PayloadJson, DateTimeOffset OccurredAt);

public async Task<OrderDetailDto?> GetDetailAsync(Guid id, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    return await db.PurchaseOrders.AsNoTracking().Where(o => o.Id == id)
        .Select(o => new OrderDetailDto(o.Id, o.Status, o.Platform.Code, o.Opportunity.Match.SupplierProduct.TitleRaw,
            o.Opportunity.Match.SupplierProduct.Url, o.Opportunity.Match.SupplierProduct.ImageUrl, o.OpportunityId,
            o.Opportunity.Match.SupplierProductId, o.RequestedQty, o.EstTotalBrl, o.FxRateLocked,
            o.Opportunity.Match.SupplierProduct.Currency, o.User.Email!, o.CreatedAt, o.UpdatedAt))
        .FirstOrDefaultAsync(ct);
}

public async Task<IReadOnlyList<OrderEventDto>> GetTimelineAsync(Guid id, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    return await db.PurchaseEvents.AsNoTracking().Where(e => e.PurchaseOrderId == id)
        .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id)
        .Select(e => new OrderEventDto(e.Id, e.Step, e.Status, e.Message, e.ScreenshotUrl, e.Payload, e.OccurredAt)).ToListAsync(ct);
}

public Task ApproveCheckoutAsync(Guid id, Guid userId, CancellationToken ct) =>
    TransitionAsync(id, userId, from: ["AddedToCart", "PriceChanged"], to: "CheckoutApproved", step: "CheckoutApproved", msg: "Checkout aprovado pelo usuário",
        publish: () => new CheckoutApproved(id), ct);

public Task CancelAsync(Guid id, Guid userId, string? reason, CancellationToken ct) =>
    TransitionAsync(id, userId, from: ["Created", "Queued", "AwaitingHuman", "PriceChanged", "AddedToCart"], to: "Cancelled", step: "Cancelled",
        msg: reason ?? "Cancelado pelo usuário", publish: () => new PurchaseCancelled(id), ct);

public Task ResolveCaptchaAsync(Guid id, Guid userId, string code, CancellationToken ct) =>
    TransitionAsync(id, userId, from: ["AwaitingHuman"], to: "Running", step: "CaptchaResolved", msg: "Código informado pelo usuário",
        publish: () => new CaptchaResolved(id, code), ct);

private async Task TransitionAsync(Guid id, Guid userId, string[] from, string to, string step, string msg, Func<object> publish, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var now = DateTimeOffset.UtcNow;
    // transição atômica: só muda se ainda estiver em um dos estados de origem (evita corrida com o worker)
    var changed = await db.PurchaseOrders.Where(o => o.Id == id && from.Contains(o.Status))
        .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, to).SetProperty(o => o.UpdatedAt, now), ct);
    if (changed == 0) throw new DomainException("O pedido mudou de estado; atualize a página.");

    db.PurchaseEvents.Add(new PurchaseEvent { PurchaseOrderId = id, Step = step, Status = "ok", Message = msg, OccurredAt = now,
        Payload = JsonSerializer.Serialize(new { userId }) });
    await db.SaveChangesAsync(ct);

    await broadcaster.PublishAsync(new OrderStepChanged(id, step, "ok", msg, null, now, to));   // reflete na própria UI e em outras abas
    if (options.Value.PublishEnabled) await bus.Publish(publish(), ct);
}
```

Construtor de `OrderService` passa a receber `OrderProgressBroadcaster broadcaster` e `IOptions<PurchaseOptions> options`. Mensagens `CheckoutApproved`, `PurchaseCancelled`, `CaptchaResolved` ficam em `ChinaMarket.Core/Messaging` (coordenar com `dotnet-core-data`).

### 3. `Components/Pages/OrderDetail.razor`

```razor
@page "/pedidos/{Id:guid}"
@rendermode InteractiveServer
@attribute [Authorize]
@inject OrderService Orders
@inject OrderProgressBroadcaster Progress
@inject IDialogService Dialogs
@inject ISnackbar Snackbar
@inject AuthenticationStateProvider Auth
@inject IOptions<PurchaseOptions> Options
@implements IAsyncDisposable

<PageTitle>Pedido @Id.ToString("N")[..8] — ChinaMarket</PageTitle>

@if (_o is null) { <MudProgressLinear Indeterminate="true" /> return; }

<PageHeader Title="@($"Pedido {Id.ToString("N")[..8]}")" Subtitle="@($"{_o.SupplierTitle} · {_o.RequestedQty} un · criado {_o.CreatedAt.ToLocalTime():dd/MM HH:mm} por {_o.UserEmail}")">
    <Actions>
        <OrderStatusChip Status="@_o.Status" Size="Size.Medium" />
        <MudButton Href="@($"/produtos/{_o.SupplierProductId}")" Variant="Variant.Text" StartIcon="@Icons.Material.Filled.Inventory2">Produto</MudButton>
    </Actions>
</PageHeader>

@if (!Options.Value.WorkerEnabled)
{
    <MudAlert Severity="Severity.Info" Class="mb-3" Icon="@Icons.Material.Filled.Construction">
        O robô de compra ainda não está ativo (Fase 5). O pedido fica registrado em <b>Criado</b>; as ações abaixo serão liberadas quando o worker for ligado.
    </MudAlert>
}
@if (_o.Status == "PriceChanged") { <MudAlert Severity="Severity.Warning" Class="mb-3">O preço no fornecedor variou mais de 5% em relação ao travado. Reaprove ou cancele.</MudAlert> }
@if (_o.Status == "AwaitingHuman") { <MudAlert Severity="Severity.Warning" Class="mb-3">O robô precisa de ajuda humana (CAPTCHA/2FA). Veja o último screenshot.</MudAlert> }

<MudPaper Elevation="1" Class="pa-4 mb-3">
    <MudStepper @bind-ActiveIndex="_stepIndex" NonLinear="false" ShowResetButton="false" ShowNavigationButtons="false" HeaderNavigation="false">
        @foreach (var s in Steps)
        {
            <MudStep Title="@OrderStatusChip.Describe(s).Label" Completed="@(StepIndexOf(_o.Status) > StepIndexOf(s))"
                     HasError="@(_o.Status == "Failed" && s == "Running")" Skipped="@(_o.Status == "Cancelled")" />
        }
    </MudStepper>
</MudPaper>

<MudGrid>
    <MudItem xs="12" md="8">
        <MudPaper Elevation="1" Class="pa-4">
            <MudText Typo="Typo.h6" Class="mb-3">Timeline <MudChip T="string" Size="Size.Small" Variant="Variant.Text" Color="@(_live ? Color.Success : Color.Default)" Icon="@Icons.Material.Filled.Circle">@(_live ? "ao vivo" : "reconectando")</MudChip></MudText>
            @if (_events.Count == 0) { <MudText Class="mud-text-secondary">Nenhum evento ainda.</MudText> }
            <MudTimeline TimelinePosition="TimelinePosition.Start" TimelineOrientation="TimelineOrientation.Vertical">
                @foreach (var e in _events)
                {
                    <MudTimelineItem Color="@(e.Status switch { "error" => Color.Error, "warn" => Color.Warning, _ => Color.Success })" Size="Size.Small" Variant="Variant.Filled">
                        <ItemOpposite><MudText Typo="Typo.caption">@e.OccurredAt.ToLocalTime().ToString("dd/MM HH:mm:ss")</MudText></ItemOpposite>
                        <ItemContent>
                            <MudText Typo="Typo.subtitle2">@e.Step</MudText>
                            @if (e.Message is not null) { <MudText Typo="Typo.body2">@e.Message</MudText> }
                            @if (e.ScreenshotUrl is not null)
                            {
                                <MudImage Src="@e.ScreenshotUrl" Width="160" Class="rounded mt-1 cursor-pointer" ObjectFit="ObjectFit.Cover" Alt="@($"Screenshot {e.Step}")"
                                          @onclick="() => OpenScreenshotAsync(e)" />
                            }
                        </ItemContent>
                    </MudTimelineItem>
                }
            </MudTimeline>
        </MudPaper>
    </MudItem>
    <MudItem xs="12" md="4">
        <MudPaper Elevation="1" Class="pa-4 mb-3">
            <MudText Typo="Typo.h6" Class="mb-2">Resumo</MudText>
            <MudSimpleTable Dense="true" Elevation="0"><tbody>
                <tr><td>Fornecedor</td><td class="text-right"><PlatformIcon Code="@_o.Platform" /></td></tr>
                <tr><td>Quantidade</td><td class="text-right">@_o.RequestedQty</td></tr>
                <tr><td>Câmbio travado (@_o.Currency)</td><td class="text-right">@_o.FxRateLocked.ToString("N4", PtBr)</td></tr>
                <tr><td>Total estimado</td><td class="text-right"><b><MoneyText Value="_o.EstTotalBrl" /></b></td></tr>
            </tbody></MudSimpleTable>
        </MudPaper>
        <MudPaper Elevation="1" Class="pa-4">
            <MudText Typo="Typo.h6" Class="mb-2">Ações</MudText>
            <MudStack Spacing="2">
                <MudButton Variant="Variant.Filled" Color="Color.Success" StartIcon="@Icons.Material.Filled.ThumbUp" FullWidth="true"
                           Disabled="@(!CanApprove)" OnClick="ApproveAsync">Aprovar checkout</MudButton>
                <MudButton Variant="Variant.Outlined" Color="Color.Warning" StartIcon="@Icons.Material.Filled.Password" FullWidth="true"
                           Disabled="@(!CanCaptcha)" OnClick="ResolveCaptchaAsync">Resolver CAPTCHA / 2FA</MudButton>
                <MudButton Variant="Variant.Outlined" Color="Color.Error" StartIcon="@Icons.Material.Filled.Cancel" FullWidth="true"
                           Disabled="@(!CanCancel)" OnClick="CancelAsync">Cancelar pedido</MudButton>
                <MudText Typo="Typo.caption" Class="mud-text-secondary">O robô nunca conclui o pagamento. Você paga manualmente após "Aguardando pagamento".</MudText>
            </MudStack>
        </MudPaper>
    </MudItem>
</MudGrid>

@code {
    [Parameter] public Guid Id { get; set; }
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly string[] Steps = ["Created", "Queued", "Running", "AddedToCart", "CheckoutApproved", "AwaitingPayment", "Completed"];

    private OrderDetailDto? _o; private List<OrderEventDto> _events = []; private int _stepIndex; private bool _busy, _live; private Guid _userId;
    private Func<OrderStepChanged, Task>? _handler;

    private bool Worker => Options.Value.WorkerEnabled;
    private bool CanApprove => Worker && !_busy && _o?.Status is "AddedToCart" or "PriceChanged";
    private bool CanCaptcha => Worker && !_busy && _o?.Status == "AwaitingHuman";
    private bool CanCancel  => Worker && !_busy && _o?.Status is "Created" or "Queued" or "AwaitingHuman" or "PriceChanged" or "AddedToCart";

    protected override async Task OnInitializedAsync()
    {
        _userId = Guid.Parse((await Auth.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        await ReloadAsync();
        _handler = OnStepChangedAsync;              // guarda a referência para conseguir cancelar a assinatura
        Progress.StepChanged += _handler;
        _live = true;
    }

    private async Task ReloadAsync()
    {
        _o = await Orders.GetDetailAsync(Id, CancellationToken.None);
        if (_o is null) return;
        _events = [.. await Orders.GetTimelineAsync(Id, CancellationToken.None)];
        _stepIndex = Math.Max(0, StepIndexOf(_o.Status));
    }

    private static int StepIndexOf(string status) => status switch
    {
        "AwaitingHuman" or "PriceChanged" or "Failed" => 2, "Cancelled" => -1, _ => Array.IndexOf(Steps, status) };

    // Chamado pela thread do Redis listener — FORA do sync context do circuito. Tudo que toca estado passa por InvokeAsync.
    private Task OnStepChangedAsync(OrderStepChanged evt)
    {
        if (evt.OrderId != Id) return Task.CompletedTask;
        return InvokeAsync(async () =>
        {
            _events.Add(new OrderEventDto(0, evt.Step, evt.Status, evt.Message, evt.ScreenshotUrl, null, evt.OccurredAt));
            if (evt.NewOrderStatus is not null && _o is not null) { _o = _o with { Status = evt.NewOrderStatus, UpdatedAt = evt.OccurredAt }; _stepIndex = Math.Max(0, StepIndexOf(_o.Status)); }
            if (evt.Step is "AddedToCart" or "AwaitingHuman" or "PriceChanged") Snackbar.Add($"Pedido: {evt.Step}", Severity.Info);
            StateHasChanged();
            if (evt.ScreenshotUrl is not null) await Task.CompletedTask;   // placeholder para pré-carregar imagem se necessário
        });
    }

    private Task ApproveAsync() => RunAsync(() => Orders.ApproveCheckoutAsync(Id, _userId, CancellationToken.None), "Checkout aprovado. O robô seguirá até antes do pagamento.");
    private async Task CancelAsync()
    {
        var ok = await Dialogs.ShowMessageBox("Cancelar pedido", "Tem certeza? O carrinho no fornecedor não é limpo automaticamente.", yesText: "Cancelar pedido", cancelText: "Voltar");
        if (ok == true) await RunAsync(() => Orders.CancelAsync(Id, _userId, null, CancellationToken.None), "Pedido cancelado.");
    }
    private async Task ResolveCaptchaAsync()
    {
        var last = _events.LastOrDefault(e => e.ScreenshotUrl is not null);
        var dlg = await Dialogs.ShowAsync<CaptchaDialog>("Resolver CAPTCHA / 2FA", new DialogParameters<CaptchaDialog> { { d => d.ScreenshotUrl, last?.ScreenshotUrl } });
        var r = await dlg.Result;
        if (r is { Canceled: false, Data: string code } && code.Length > 0)
            await RunAsync(() => Orders.ResolveCaptchaAsync(Id, _userId, code, CancellationToken.None), "Código enviado ao robô.");
    }

    private async Task RunAsync(Func<Task> action, string success)
    {
        _busy = true;
        try { await action(); Snackbar.Add(success, Severity.Success); await ReloadAsync(); }
        catch (DomainException ex) { Snackbar.Add(ex.Message, Severity.Warning); await ReloadAsync(); }
        catch (Exception) { Snackbar.Add("Falha ao executar a ação.", Severity.Error); throw; }
        finally { _busy = false; }
    }

    private Task OpenScreenshotAsync(OrderEventDto e) => Dialogs.ShowAsync<ScreenshotDialog>(e.Step,
        new DialogParameters<ScreenshotDialog> { { d => d.Url, e.ScreenshotUrl! }, { d => d.Caption, $"{e.Step} · {e.OccurredAt.ToLocalTime():dd/MM HH:mm:ss}" } },
        new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true, CloseButton = true, CloseOnEscapeKey = true });

    public ValueTask DisposeAsync()
    {
        if (_handler is not null) Progress.StepChanged -= _handler;   // obrigatório: senão o singleton segura o circuito morto
        _live = false;
        return ValueTask.CompletedTask;
    }
}
```

### 4. Diálogos

```razor
@* Components/Dialogs/ScreenshotDialog.razor *@
<MudDialog>
    <DialogContent>
        <MudImage Src="@Url" Fluid="true" Alt="@Caption" Class="rounded" />
        <MudText Typo="Typo.caption" Class="mt-2">@Caption · <MudLink Href="@Url" Target="_blank">abrir original</MudLink></MudText>
    </DialogContent>
</MudDialog>
@code { [CascadingParameter] IMudDialogInstance Dialog { get; set; } = default!; [Parameter, EditorRequired] public string Url { get; set; } = ""; [Parameter] public string? Caption { get; set; } }
```

```razor
@* Components/Dialogs/CaptchaDialog.razor *@
<MudDialog>
    <DialogContent>
        @if (ScreenshotUrl is not null) { <MudImage Src="@ScreenshotUrl" Fluid="true" Class="rounded mb-3" Alt="Tela atual do robô" /> }
        <MudTextField @bind-Value="_code" Label="Código do CAPTCHA / 2FA" Immediate="true" AutoFocus="true" MaxLength="12" />
    </DialogContent>
    <DialogActions>
        <MudButton OnClick="() => Dialog.Cancel()">Voltar</MudButton>
        <MudButton Color="Color.Primary" Variant="Variant.Filled" Disabled="@(string.IsNullOrWhiteSpace(_code))" OnClick="() => Dialog.Close(DialogResult.Ok(_code.Trim()))">Enviar</MudButton>
    </DialogActions>
</MudDialog>
@code { [CascadingParameter] IMudDialogInstance Dialog { get; set; } = default!; [Parameter] public string? ScreenshotUrl { get; set; } private string _code = ""; }
```

### 5. Configuração

```json
// appsettings.json
"Purchase": { "PublishEnabled": false, "WorkerEnabled": false }
```
`builder.Services.Configure<PurchaseOptions>(builder.Configuration.GetSection("Purchase"));`. A Fase 5 vira ambas para `true`.

## Critérios de aceite (Given/When/Then)

- **Given** pedido `Created` recém-criado pelo 04-02, **When** abro `/pedidos/{id}`, **Then** vejo stepper com "Criado" ativo, timeline vazia ou com evento inicial, resumo com câmbio travado, alerta informando que o worker está desligado e os 3 botões desabilitados.
- **Given** `Purchase:WorkerEnabled=true` e pedido `AddedToCart`, **Then** "Aprovar checkout" e "Cancelar" habilitados, "Resolver CAPTCHA" desabilitado.
- **Given** a página aberta, **When** `redis-cli PUBLISH chinamarket:order-progress '{"orderId":"<id>","step":"LoggedIn","status":"ok","message":"ok","occurredAt":"2026-08-20T12:00:00Z","newOrderStatus":"Running"}'`, **Then** em < 1 s a timeline ganha o item, o chip vai para "Executando" e o stepper avança — sem exceção `The current thread is not associated with the Dispatcher`.
- **Given** evento de outro `orderId`, **Then** a página ignora.
- **Given** fecho a aba, **Then** `DisposeAsync` remove o handler (verificável pelo contador `StepChanged.GetInvocationList().Length` em teste).
- **Given** clico no screenshot, **Then** abre lightbox em `MaxWidth.Large` com link para o original.
- **Given** worker ligado e clico Aprovar em pedido que já mudou de estado, **Then** Snackbar "O pedido mudou de estado" e a página recarrega.

## Testes

- `OrderProgressBroadcasterTests`: handler que lança `ObjectDisposedException` não derruba os demais; handler removido não é chamado.
- `OrderServiceTransitionTests` (Testcontainers): `ApproveCheckoutAsync` de `AddedToCart` → `CheckoutApproved` + 1 `purchase_event`; de `Running` lança `DomainException` e não grava evento; `CancelAsync` de `Completed` falha.
- `RedisProgressListenerTests` (Testcontainers Redis): publicar JSON no canal chama o broadcaster; JSON inválido só loga.
- bUnit `OrderDetailPageTests`: com serviços fakes e broadcaster real, disparar `PublishAsync` de outra thread (`Task.Run`) e afirmar que a timeline renderiza o novo item (`cut.WaitForAssertion`); botões desabilitados com `WorkerEnabled=false`; `DisposeAsync` remove assinatura.
- bUnit `CaptchaDialogTests`: Enviar desabilitado com campo vazio; retorna o código.

## Definition of Done

- [ ] `OrderProgressBroadcaster` (singleton) e `RedisProgressListener` (hosted) registrados e tolerantes a falhas de handler.
- [ ] `OrderService` com `GetDetailAsync`, `GetTimelineAsync`, `ApproveCheckoutAsync`, `CancelAsync`, `ResolveCaptchaAsync` (transição atômica por `ExecuteUpdate` condicional).
- [ ] `OrderDetail.razor` com stepper, timeline, lightbox, ações, assinatura via `InvokeAsync` e `IAsyncDisposable`.
- [ ] `PurchaseOptions` com flags em `appsettings`; botões desabilitados quando `WorkerEnabled=false`.
- [ ] Diálogos em `Components/Dialogs/`.
- [ ] Testes verdes, incluindo o de thread externa no bUnit; build `-warnaserror`.
- [ ] Smoke: `redis-cli PUBLISH` atualiza a página aberta.

## Riscos e observações

- **`StateHasChanged` fora do sync context**: o evento chega na thread do Redis. Qualquer acesso a campos do componente ou chamada a `StateHasChanged` fora de `InvokeAsync` lança `InvalidOperationException` e pode derrubar o circuito. O handler inteiro está dentro de `InvokeAsync` — manter assim.
- **Ciclo de vida do circuito / vazamento**: o broadcaster é singleton; esquecer `-=` no `DisposeAsync` mantém o componente vivo para sempre e, pior, invoca `InvokeAsync` em circuito morto. O broadcaster engole `ObjectDisposedException` como segunda linha de defesa.
- **DbContext longo**: nenhum; cada método abre e fecha o contexto. `ReloadAsync` após ação evita divergência entre o estado otimista e o banco.
- **Corrida worker × usuário**: `ExecuteUpdate` condicional ao estado de origem garante que só uma transição vence; o perdedor recebe `DomainException`.
- **Múltiplas réplicas**: o evento em processo só alcança circuitos da mesma instância; com > 1 réplica, o Redis Pub/Sub já entrega a todas (cada uma tem seu listener) — o desenho escala sem mudança.
- **Screenshots**: URLs do Object Storage devem ser assinadas/expiráveis ou servidas por endpoint autenticado; definir na Fase 5 (`purchase-bot`).

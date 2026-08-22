# 07 — Dashboard: ações da página `/pedidos/{id}` e notificações

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | blazor-mudblazor-ui |
| Depende de | 05-01, 05-03 (`CaptchaResolved`), 05-06 (métodos do `OrderService`), 04-05 (página `/pedidos/{id}` com timeline e assinatura de `OrderStepChanged`) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Ligar os botões da página de pedido aos métodos do `OrderService`, exibindo apenas as ações válidas para o estado atual (derivadas de `OrderStateMachine.TargetsOf`), com confirmação em `MudDialog`, feedback em `MudSnackbar`, botões desabilitados durante `await`, diálogo de CAPTCHA com screenshot e campo de código, e notificações (Snackbar global + Telegram opcional) quando um pedido entra em `AwaitingHuman`, `PriceChanged`, `AddedToCart` ou `AwaitingPayment`.

## Contexto (arquitetura)

- §4.1: `U → FE: Resolve CAPTCHA/2FA via VNC ou informa código`; `U → FE: Revisa carrinho e clica "Aprovar checkout"`; `HUB: Solicita reaprovação` (PriceChanged); `HUB: AwaitingPayment (link + screenshot)`; `U → S: conclui pagamento manualmente`.
- §4.2: ações humanas correspondem a arestas: `AwaitingHuman → Running` (resolver), `PriceChanged → Running` (reaprovar), `AddedToCart → CheckoutApproved` (aprovar), `AwaitingPayment → Completed` (marcar pago), `* → Cancelled`, `Failed → Queued` (retry).
- §4.3 **Idempotência**: "o botão fica desabilitado durante o `await`".
- §6 tela 4 Pedidos: "timeline com eventos e screenshots em tempo real (SignalR); botões 'Aprovar checkout', 'Cancelar', 'Resolver CAPTCHA' (iframe noVNC opcional)". §6.1: `MudTimeline`, `MudImage` lightbox, `MudStepper`, `MudAlert` para `PriceChanged`/`AwaitingHuman`; diálogos em `Components/Dialogs/`; `ISnackbar` em toda escrita; `IAsyncDisposable` nas páginas com assinatura.
- §1.3: serviços com `IDbContextFactory`; componentes só recebem DTOs.

## Escopo

**Dentro**
- `Components/Pages/OrderDetail.razor` (ajustes): barra de ações `OrderActionsBar`, alertas por estado, link de pagamento, badge "Aguardando cotação Rakumart".
- Diálogos: `ConfirmActionDialog`, `ResolveCaptchaDialog`, `ReapprovePriceDialog`, `MarkPaidDialog`, `CancelOrderDialog`.
- `OrderService.ResolveCaptchaAsync` (publica `CaptchaResolved` no Redis) e `GetActionsAsync` (DTO de ações permitidas).
- `INotifier` + `TelegramNotifier` + `SnackbarNotifier` (global, via `OrderProgressBroadcaster`), `NotificationOptions`.
- Fallback de polling (10 s) quando o Redis Pub/Sub estiver indisponível.

**Fora**
- noVNC embutido (apenas link externo configurável).
- Lista de pedidos `/pedidos` (já existe em 04-05; aqui só o badge de "ação necessária").

## Tarefas

### 1. DTOs e ações permitidas — `src/ChinaMarket.Web/Services/OrderService.cs`

```csharp
public sealed record OrderActions(bool CanApproveCheckout, bool CanReapprovePrice, bool CanResolveCaptcha, bool CanMarkPaid,
                                  bool CanCancel, bool CanRetry, bool CanRequeue, bool NeedsCaptchaCode, string? VncUrl, string? PaymentUrl,
                                  string? LastScreenshotUrl, decimal? ExpectedPrice, decimal? ActualPrice, decimal? DeltaPct, bool AwaitingRakumartQuote);

public async Task<OrderActions> GetActionsAsync(Guid orderId, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var o = await db.PurchaseOrders.AsNoTracking().Where(p => p.Id == orderId)
        .Select(p => new { p.Status, PlatformCode = p.Platform.Code }).FirstAsync(ct);
    var lastEv = await db.PurchaseEvents.AsNoTracking().Where(e => e.PurchaseOrderId == orderId)
        .OrderByDescending(e => e.OccurredAt).Select(e => new { e.Step, e.ScreenshotUrl, e.Payload }).FirstOrDefaultAsync(ct);
    var mismatch = await db.PurchaseEvents.AsNoTracking().Where(e => e.PurchaseOrderId == orderId && e.Step == OrderSteps.PriceMismatch)
        .OrderByDescending(e => e.OccurredAt).Select(e => e.Payload).FirstOrDefaultAsync(ct);
    var awaitingQuote = o.PlatformCode == PlatformCode.Rakumart && o.Status == OrderStatus.CheckoutApproved
        && await db.RakumartQuotes.AnyAsync(q => q.PurchaseOrderId == orderId && q.Status != RakumartQuoteStatus.Released, ct);
    var t = OrderStateMachine.TargetsOf(o.Status).ToHashSet();
    return new(
        CanApproveCheckout: o.Status == OrderStatus.AddedToCart && t.Contains(OrderStatus.CheckoutApproved),
        CanReapprovePrice:  o.Status == OrderStatus.PriceChanged,
        CanResolveCaptcha:  o.Status == OrderStatus.AwaitingHuman,
        CanMarkPaid:        o.Status == OrderStatus.AwaitingPayment,
        CanCancel:          t.Contains(OrderStatus.Cancelled),
        CanRetry:           o.Status == OrderStatus.Failed,
        CanRequeue:         o.Status == OrderStatus.Created,
        NeedsCaptchaCode:   lastEv?.Payload?.RootElement.TryGetProperty("needsCode", out var nc) == true && nc.GetBoolean(),
        VncUrl:             notif.Value.VncUrl,
        PaymentUrl:         lastEv?.Payload?.RootElement.TryGetProperty("PaymentPageUrl", out var pu) == true ? pu.GetString()
                          : lastEv?.Payload?.RootElement.TryGetProperty("paymentUrl", out var pu2) == true ? pu2.GetString() : null,
        LastScreenshotUrl:  lastEv?.ScreenshotUrl,
        ExpectedPrice:      mismatch?.RootElement.GetProperty("Expected").GetDecimal(),
        ActualPrice:        mismatch?.RootElement.GetProperty("Actual").GetDecimal(),
        DeltaPct:           mismatch?.RootElement.GetProperty("Pct").GetDecimal(),
        AwaitingRakumartQuote: awaitingQuote);
}

public async Task ResolveCaptchaAsync(Guid orderId, string? code, bool confirmedManually, Guid userId, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var status = await db.PurchaseOrders.AsNoTracking().Where(p => p.Id == orderId).Select(p => p.Status).FirstAsync(ct);
    if (status != OrderStatus.AwaitingHuman) throw new InvalidOrderTransitionException(orderId, status, OrderStatus.Running);
    await transitioner.AppendEventAsync(orderId, OrderSteps.CaptchaResolved,
        code is null ? "Usuário confirmou resolução manual" : "Usuário informou código de verificação", payload: new { userId, hasCode = code is not null }, ct: ct);
    await redis.GetSubscriber().PublishAsync(RedisChannel.Literal($"orders:human:{orderId:N}"),
        JsonSerializer.Serialize(new CaptchaResolved(orderId, code, confirmedManually, userId)));
}
```

O código do CAPTCHA **não** é gravado no banco (só `hasCode`).

### 2. Barra de ações — `src/ChinaMarket.Web/Components/Shared/OrderActionsBar.razor`

```razor
@inject OrderService Orders
@inject IDialogService Dialogs
@inject ISnackbar Snackbar

<MudPaper Class="pa-3 d-flex flex-wrap gap-2 align-center" Elevation="0">
    @if (Actions.CanApproveCheckout)
    {
        <MudButton Color="Color.Success" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.ShoppingCartCheckout"
                   Disabled="_busy" OnClick="() => RunAsync(ApproveAsync)">@(Platform == PlatformCode.Rakumart ? "Enviar para cotação" : "Aprovar checkout")</MudButton>
    }
    @if (Actions.CanReapprovePrice)
    {
        <MudButton Color="Color.Warning" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.PriceChange" Disabled="_busy" OnClick="() => RunAsync(ReapproveAsync)">Reaprovar preço</MudButton>
    }
    @if (Actions.CanResolveCaptcha)
    {
        <MudButton Color="Color.Info" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.Security" Disabled="_busy" OnClick="() => RunAsync(ResolveCaptchaAsync)">Resolver CAPTCHA</MudButton>
    }
    @if (Actions.CanMarkPaid)
    {
        <MudButton Href="@Actions.PaymentUrl" Target="_blank" Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.OpenInNew" Disabled="@(Actions.PaymentUrl is null)">Abrir página de pagamento</MudButton>
        <MudButton Color="Color.Primary" Variant="Variant.Filled" StartIcon="@Icons.Material.Filled.Paid" Disabled="_busy" OnClick="() => RunAsync(MarkPaidAsync)">Pagamento concluído</MudButton>
    }
    @if (Actions.CanRetry)   { <MudButton Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.Replay" Disabled="_busy" OnClick="() => RunAsync(RetryAsync)">Tentar novamente</MudButton> }
    @if (Actions.CanRequeue) { <MudButton Variant="Variant.Outlined" StartIcon="@Icons.Material.Filled.Send" Disabled="_busy" OnClick="() => RunAsync(RequeueAsync)">Reenfileirar</MudButton> }
    <MudSpacer />
    @if (Actions.CanCancel)
    {
        <MudButton Color="Color.Error" Variant="Variant.Text" StartIcon="@Icons.Material.Filled.Cancel" Disabled="_busy" OnClick="() => RunAsync(CancelAsync)">Cancelar pedido</MudButton>
    }
</MudPaper>

@code {
    [Parameter, EditorRequired] public Guid OrderId { get; set; }
    [Parameter, EditorRequired] public OrderActions Actions { get; set; } = default!;
    [Parameter] public PlatformCode Platform { get; set; }
    [Parameter] public EventCallback Changed { get; set; }
    [CascadingParameter] private Task<AuthenticationState> AuthState { get; set; } = default!;
    private bool _busy;

    private async Task RunAsync(Func<Guid, Task<bool>> action)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var userId = Guid.Parse((await AuthState).User.FindFirstValue(ClaimTypes.NameIdentifier)!);
            if (await action(userId)) await Changed.InvokeAsync();
        }
        catch (InvalidOrderTransitionException e) { Snackbar.Add($"Ação não permitida: o pedido está em {e.From}.", Severity.Warning); await Changed.InvokeAsync(); }
        catch (Exception e) { Snackbar.Add($"Erro: {e.Message}", Severity.Error); }
        finally { _busy = false; }
    }

    private async Task<bool> ApproveAsync(Guid userId)
    {
        var ok = await Dialogs.ShowMessageBox("Aprovar checkout",
            Platform == PlatformCode.Rakumart ? "O robô enviará o carrinho para cotação da Rakumart. O pagamento será feito por você após a liberação."
                                              : "O robô avançará até a tela de pagamento e parará. Nenhum pagamento será efetuado automaticamente.",
            yesText: "Aprovar", cancelText: "Voltar");
        if (ok != true) return false;
        await Orders.ApproveCheckoutAsync(OrderId, userId, default);
        Snackbar.Add("Checkout aprovado. O robô está retomando a sessão.", Severity.Success);
        return true;
    }

    private async Task<bool> ResolveCaptchaAsync(Guid userId)
    {
        var p = new DialogParameters<ResolveCaptchaDialog> { { x => x.ScreenshotUrl, Actions.LastScreenshotUrl }, { x => x.NeedsCode, Actions.NeedsCaptchaCode }, { x => x.VncUrl, Actions.VncUrl } };
        var dlg = await Dialogs.ShowAsync<ResolveCaptchaDialog>("Resolver CAPTCHA / 2FA", p, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        var r = await dlg.Result;
        if (r is null || r.Canceled) return false;
        var (code, manual) = ((string? Code, bool Manual))r.Data!;
        await Orders.ResolveCaptchaAsync(OrderId, code, manual, userId, default);
        Snackbar.Add("Resolução enviada ao robô.", Severity.Info);
        return true;
    }
    /* ReapproveAsync → ReapprovePriceDialog (mostra Expected/Actual/Delta); MarkPaidAsync → MarkPaidDialog (campo nº pedido externo opcional);
       CancelAsync → CancelOrderDialog (motivo opcional, aviso "o carrinho será limpo"); RetryAsync/RequeueAsync → ShowMessageBox simples. */
}
```

### 3. `ResolveCaptchaDialog` — `src/ChinaMarket.Web/Components/Dialogs/ResolveCaptchaDialog.razor`

```razor
<MudDialog>
    <DialogContent>
        <MudStack Spacing="2">
            @if (ScreenshotUrl is not null) { <MudImage Src="@ScreenshotUrl" Fluid="true" Class="rounded-lg" Alt="Screenshot do desafio" /> }
            @if (VncUrl is not null) { <MudAlert Severity="Severity.Info">Resolva o desafio no navegador do robô: <MudLink Href="@VncUrl" Target="_blank">abrir VNC</MudLink>. Depois clique em "Já resolvi".</MudAlert> }
            @if (NeedsCode)
            {
                <MudTextField @bind-Value="_code" Label="Código de verificação" Variant="Variant.Outlined" Immediate="true"
                              Validation="@(new Func<string?, string?>(v => string.IsNullOrWhiteSpace(v) || v.Trim().Length is < 4 or > 8 ? "Informe 4 a 8 caracteres" : null))" />
            }
        </MudStack>
    </DialogContent>
    <DialogActions>
        <MudButton OnClick="() => MudDialog.Cancel()">Voltar</MudButton>
        @if (NeedsCode) { <MudButton Color="Color.Primary" Variant="Variant.Filled" Disabled="@(string.IsNullOrWhiteSpace(_code))" OnClick="() => MudDialog.Close(DialogResult.Ok((_code!.Trim(), false)))">Enviar código</MudButton> }
        else { <MudButton Color="Color.Primary" Variant="Variant.Filled" OnClick="() => MudDialog.Close(DialogResult.Ok(((string?)null, true)))">Já resolvi</MudButton> }
    </DialogActions>
</MudDialog>
@code {
    [CascadingParameter] IMudDialogInstance MudDialog { get; set; } = default!;
    [Parameter] public string? ScreenshotUrl { get; set; }
    [Parameter] public bool NeedsCode { get; set; }
    [Parameter] public string? VncUrl { get; set; }
    private string? _code;
}
```

### 4. Página — `Components/Pages/OrderDetail.razor` (ajustes sobre 04-05)

- Injeta `OrderService`; carrega `_actions = await Orders.GetActionsAsync(Id)` no `OnInitializedAsync` e **a cada** `OrderStepChanged` recebido (`await InvokeAsync(async () => { _actions = await Orders.GetActionsAsync(Id); StateHasChanged(); })`).
- `MudAlert` contextual acima da timeline: `AwaitingHuman` (Warning, texto da instrução do evento), `PriceChanged` (Warning, "Preço variou X% — reaprove ou cancele"), `AddedToCart` (Success, "Revise o carrinho no screenshot e aprove"), `AwaitingPayment` (Info, link + "o robô não efetua pagamento"), `CheckoutApproved` + `AwaitingRakumartQuote` (Info, "Aguardando cotação Rakumart — última verificação às HH:mm"), `Failed` (Error, última mensagem + link do trace), `Cancelled`/`Completed` (Normal).
- `<OrderActionsBar OrderId="Id" Actions="_actions" Platform="_order.Platform" Changed="ReloadAsync" />`.
- Fallback de polling: `PeriodicTimer(10 s)` que recarrega timeline + ações enquanto `!OrderStateMachine.IsTerminal(status)`; para ao detectar estado terminal; `IAsyncDisposable` cancela timer e assinatura.
- `MudStepper` já existente recebe os 11 estados agrupados em 6 passos visuais (Criado → Na fila → Executando → Carrinho → Checkout → Pago), com `AwaitingHuman`/`PriceChanged`/`Failed` marcando o passo atual como `Error`/`Warning`.

### 5. Notificações — `src/ChinaMarket.Web/Notifications/`

```csharp
public enum NotificationKind { AwaitingHuman, PriceChanged, AddedToCart, AwaitingPayment, Failed, Completed }
public interface INotifier { Task NotifyAsync(Guid orderId, NotificationKind kind, string message, CancellationToken ct); }

public sealed class NotificationOptions { public string? TelegramBotToken { get; init; } public string? TelegramChatId { get; init; } public string? VncUrl { get; init; } public string PublicBaseUrl { get; init; } = "http://localhost:5000"; }

public sealed class TelegramNotifier(HttpClient http, IOptions<NotificationOptions> o, ILogger<TelegramNotifier> log) : INotifier
{
    public async Task NotifyAsync(Guid orderId, NotificationKind kind, string message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(o.Value.TelegramBotToken)) return;
        var text = $"*ChinaMarket — {Label(kind)}*\n{Escape(message)}\n[Abrir pedido]({o.Value.PublicBaseUrl}/pedidos/{orderId})";
        using var resp = await http.PostAsJsonAsync($"https://api.telegram.org/bot{o.Value.TelegramBotToken}/sendMessage",
            new { chat_id = o.Value.TelegramChatId, text, parse_mode = "MarkdownV2", disable_web_page_preview = true }, ct);
        if (!resp.IsSuccessStatusCode) log.LogWarning("Telegram falhou: {Status}", resp.StatusCode);
    }
}
public sealed class CompositeNotifier(IEnumerable<INotifier> inner) : INotifier { /* chama todos, engole exceções com log */ }
```

Registro: Web **e** Worker.Purchase (o worker notifica diretamente em `AwaitingPayment`/cotação; o Web notifica para os demais via `OrderProgressBroadcaster`). No `OrderProgressBroadcaster` (já existe), ao receber `OrderStepChanged` com `Status ∈ {AwaitingHuman, PriceChanged, AddedToCart, AwaitingPayment, Failed}`: (a) envia ao grupo `order:{id}` (já feito); (b) envia ao grupo `orders:all` o evento `OrderNeedsAttention(orderId, status, message)`; (c) chama `INotifier` (dedupe por `(orderId, status)` em `MemoryCache` 5 min para evitar spam em retries). `MainLayout.razor` assina `orders:all` e mostra `Snackbar.Add(msg, severity, cfg => cfg.Action = "Abrir"; cfg.OnClick = _ => { Nav.NavigateTo($"/pedidos/{id}"); return Task.CompletedTask; })`. Token do Telegram via variável de ambiente `Notifications__TelegramBotToken`, nunca em `appsettings.json`.

### 6. Lista `/pedidos`

Coluna "Atenção" com `MudBadge` (cor por estado) para pedidos em `OrderStateMachine.RequiresHuman`; filtro rápido "Precisam de ação". `MudDataGrid ServerData` já existente — só adicionar a coluna e o filtro no `OrderService.SearchAsync`.

## Critérios de aceite

- **Given** pedido `AddedToCart` AliExpress, **When** abro `/pedidos/{id}`, **Then** vejo alerta verde, screenshot do carrinho na timeline e somente os botões "Aprovar checkout" e "Cancelar pedido".
- **Given** clique em "Aprovar checkout" e confirmação, **When** o serviço responde, **Then** Snackbar de sucesso, botões somem (estado `CheckoutApproved`) sem recarregar a página, e um segundo clique rápido não dispara segunda chamada (`_busy`).
- **Given** pedido `AwaitingHuman` com `needsCode=true`, **When** clico "Resolver CAPTCHA", **Then** diálogo mostra screenshot e campo de código; enviar publica `CaptchaResolved` com o código; evento na timeline não contém o código.
- **Given** `AwaitingHuman` com slider, **When** diálogo, **Then** link VNC (se configurado) e botão "Já resolvi".
- **Given** `PriceChanged`, **When** "Reaprovar preço", **Then** diálogo mostra esperado/atual/Δ% e confirma; status vai a `Running`.
- **Given** `AwaitingPayment`, **When** página, **Then** botão "Abrir página de pagamento" (nova aba) e "Pagamento concluído" com campo de nº externo; após confirmar, `Completed` e stepper completo.
- **Given** estado mudou em outro circuito/aba, **When** clico uma ação inválida, **Then** Snackbar "Ação não permitida: o pedido está em X" e barra atualizada.
- **Given** Redis indisponível, **When** o worker transiciona, **Then** a página reflete em ≤ 10 s pelo polling.
- **Given** `Notifications:TelegramBotToken` configurado, **When** pedido entra em `AwaitingPayment`, **Then** mensagem chega no chat com link; em retry do mesmo estado, não duplica em 5 min.
- **Given** qualquer página aberta, **When** um pedido entra em `AwaitingHuman`, **Then** Snackbar global com ação "Abrir".

## Testes

- `OrderServiceActionsDtoTests` (Postgres Testcontainers): `GetActionsAsync` para cada um dos 11 estados retorna exatamente os flags esperados (tabela `[Theory]`); `ResolveCaptchaAsync` publica no canal certo (Redis Testcontainers) e não persiste o código.
- `OrderActionsBarTests` (bUnit + MudBlazor `AddMudServices` + `IDialogService` real com `MudDialogProvider` renderizado): botões visíveis por estado; `_busy` desabilita; exceção vira Snackbar; callback `Changed` invocado.
- `ResolveCaptchaDialogTests` (bUnit): validação de código; resultado `(code,false)` vs `(null,true)`.
- `TelegramNotifierTests`: `HttpMessageHandler` fake valida URL/corpo; sem token → no-op; dedupe no broadcaster com `MemoryCache`.
- Smoke manual: `dotnet run --project src/ChinaMarket.Web`, abrir pedido em cada estado via seed `dev-seed-orders`.

## Definition of Done

- [ ] `GetActionsAsync`, `ResolveCaptchaAsync` no `OrderService`; nenhum `DbContext` em `.razor`.
- [ ] `OrderActionsBar` + 5 diálogos em `Components/Dialogs/`; todos retornam `DialogResult`.
- [ ] `OrderDetail.razor` com alertas por estado, recarga de ações em cada evento, polling fallback, `IAsyncDisposable`.
- [ ] `INotifier` (Telegram + Composite) registrado em Web e Worker; dedupe; segredo via env.
- [ ] Snackbar global em `MainLayout` via grupo `orders:all`.
- [ ] Coluna/filtro "Precisam de ação" em `/pedidos`.
- [ ] Testes bUnit e de serviço verdes (`--filter Category=Web`); `dotnet build -warnaserror` limpo.
- [ ] Textos da UI deixam explícito: "nenhum pagamento será efetuado automaticamente".

## Riscos e observações

- **Circuito Blazor longo**: `GetActionsAsync` cria contexto curto por chamada; nunca guardar `PurchaseOrder` no componente.
- **Duplo clique entre abas**: `_busy` protege o circuito; a máquina de estados protege o banco (`xmin`) — o segundo clique recebe `InvalidOrderTransitionException` e Snackbar amigável.
- **Screenshot com dados sensíveis** (endereço): URLs `/evidence` exigem autenticação (05-02); no Telegram enviar só texto + link, nunca a imagem.
- **Markdown do Telegram**: `MarkdownV2` exige escapar `_ * [ ] ( ) ~ \` > # + - = | { } . !`; helper `Escape` com teste.
- **VNC**: link aponta para rede interna; documentar no runbook que não deve ser exposto publicamente.

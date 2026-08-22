# 06 — Aprovação humana, checkout assistido (para antes do pagamento), conclusão e cancelamento

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot + blazor-mudblazor-ui |
| Depende de | 05-01, 05-02, 05-03, 05-04, 05-05 |
| Estimativa | 4d |
| Status | todo |

## Objetivo

Fechar o ciclo human-in-the-loop: (1) `OrderService.ApproveCheckoutAsync` transiciona `AddedToCart → CheckoutApproved` e publica `CheckoutApproved`; (2) o worker retoma a sessão, avança o checkout (endereço, frete) e **para antes do pagamento**, gravando `AwaitingPayment` com link e screenshot; (3) o usuário paga manualmente e marca `Completed` no dashboard ("Pagamento concluído"), com verificação posterior opcional pelo bot; (4) `CancelAsync` funciona em qualquer estado não terminal, interrompe o worker e limpa o carrinho; (5) `ReapprovePriceAsync` e `RetryAsync` reenfileiram o pedido.

## Contexto (arquitetura)

- §4.1 passos 29–38: `U → FE: Revisa carrinho e clica "Aprovar checkout"` → `OS: ApproveCheckoutAsync` → `DB: CheckoutApproved` → `MQ: CheckoutApproved` → `W: retoma sessão` → `S: avança para checkout (endereço/frete) — PARA antes do pagamento` → `HUB: AwaitingPayment (link + screenshot)` → `U → S: conclui pagamento manualmente (PIX/cartão)` → `DB: Completed`.
- §4.2: `AddedToCart → CheckoutApproved → AwaitingPayment → Completed`; `PriceChanged → Running` (reaprovou); `Failed → Queued` (retry manual); `→ Cancelled`.
- §4.3 **Human-in-the-loop**: "O bot nunca conclui pagamento. Dois pontos de aprovação: após carrinho e antes do pagamento." **Idempotência**: botão desabilitado durante `await`.
- §4.4: AliExpress checkout direto; Rakumart para em "enviar para cotação" (05-05).
- §6.1: `OrderService.ApproveCheckoutAsync(id)`, `CancelAsync(id)`.

## Escopo

**Dentro**
- `OrderService`: `ApproveCheckoutAsync`, `ReapprovePriceAsync`, `CancelAsync`, `MarkPaidAsync`, `RetryAsync`, `RequeueAsync` (Created→Queued).
- Mensagens `CheckoutApproved(OrderId)`, `PurchaseCancelRequested(OrderId)`, `PurchaseReapproved(OrderId)`, `PaymentVerificationRequested(OrderId)`.
- `CheckoutApprovedConsumer` + `AliExpressPurchaseFlow.AdvanceCheckoutAsync` (Rakumart em 05-05).
- `PaymentVerifier` opcional (Hangfire 1h, lê "Meus pedidos" e sugere `Completed`).
- Guard-rail de código: `PaymentGuard` — lista de padrões de botão proibidos.

**Fora**
- Componentes Razor (05-07) — aqui só os métodos de serviço que eles chamam.
- Qualquer automação de pagamento (proibido por definição).

## Tarefas

### 1. Mensagens — `src/ChinaMarket.Core/Messages/PurchaseMessages.cs`

```csharp
public sealed record PurchaseRequested(Guid OrderId);                 // já existe
public sealed record CheckoutApproved(Guid OrderId, Guid ApprovedBy);
public sealed record PurchaseReapproved(Guid OrderId, Guid ApprovedBy); // PriceChanged → Running (reexecuta add-to-cart)
public sealed record PurchaseCancelRequested(Guid OrderId, Guid RequestedBy, bool ClearCart);
public sealed record PaymentVerificationRequested(Guid OrderId);
```

### 2. `OrderService` (Web) — `src/ChinaMarket.Web/Services/OrderService.cs`

```csharp
public async Task ApproveCheckoutAsync(Guid orderId, Guid userId, CancellationToken ct)
{
    await transitioner.TransitionAsync(orderId, OrderStatus.CheckoutApproved, OrderSteps.AwaitingApproval,
        $"Checkout aprovado por {await UserNameAsync(userId, ct)}", payload: new { userId }, ct: ct);   // lança InvalidOrderTransitionException se não estiver em AddedToCart
    await bus.Publish(new CheckoutApproved(orderId, userId), ct);
}

public async Task ReapprovePriceAsync(Guid orderId, Guid userId, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var last = await db.PurchaseEvents.AsNoTracking().Where(e => e.PurchaseOrderId == orderId && e.Step == OrderSteps.PriceMismatch)
        .OrderByDescending(e => e.OccurredAt).Select(e => e.Payload).FirstOrDefaultAsync(ct);
    var actual = last?.RootElement.GetProperty("Actual").GetDecimal();
    if (actual is { } a)   // re-trava o preço esperado no item para a nova execução
    {
        var item = await db.PurchaseOrderItems.FirstAsync(i => i.PurchaseOrderId == orderId, ct);
        item.UnitPriceOrig = a; item.UnitPriceBrl = a * (await db.PurchaseOrders.Where(o => o.Id == orderId).Select(o => o.FxRateLocked).FirstAsync(ct));
        await db.SaveChangesAsync(ct);
    }
    await transitioner.TransitionAsync(orderId, OrderStatus.Running, OrderSteps.CartVerified, $"Preço reaprovado ({actual:F2}) por usuário", payload: new { userId, actual }, ct: ct);
    await bus.Publish(new PurchaseReapproved(orderId, userId), ct);
}

public async Task CancelAsync(Guid orderId, Guid userId, string? reason, CancellationToken ct)
{
    await using var db = await factory.CreateDbContextAsync(ct);
    var status = await db.PurchaseOrders.AsNoTracking().Where(o => o.Id == orderId).Select(o => o.Status).FirstAsync(ct);
    var hadCart = status is OrderStatus.AddedToCart or OrderStatus.CheckoutApproved or OrderStatus.AwaitingPayment or OrderStatus.PriceChanged;
    await transitioner.TransitionAsync(orderId, OrderStatus.Cancelled, OrderSteps.Cancelled, $"Cancelado pelo usuário{(reason is null ? "" : $": {reason}")}", payload: new { userId, from = status.ToString() }, level: EventLevel.Warn, ct: ct);
    await bus.Publish(new PurchaseCancelRequested(orderId, userId, ClearCart: hadCart), ct);  // worker interrompe (se Running) e/ou limpa carrinho
}

public async Task MarkPaidAsync(Guid orderId, Guid userId, string? externalOrderNumber, CancellationToken ct)
    => await transitioner.TransitionAsync(orderId, OrderStatus.Completed, OrderSteps.Completed,
        $"Pagamento confirmado manualmente{(externalOrderNumber is null ? "" : $" — nº {externalOrderNumber}")}", payload: new { userId, externalOrderNumber }, ct: ct);

public async Task RetryAsync(Guid orderId, Guid userId, CancellationToken ct)
{
    await transitioner.TransitionAsync(orderId, OrderStatus.Queued, OrderSteps.Queued, "Reenfileirado manualmente após falha", payload: new { userId }, ct: ct);
    await bus.Publish(new PurchaseRequested(orderId), ct);
}
```

Todos os métodos recebem `userId` do `AuthenticationStateProvider` no componente (05-07) e deixam a validação de estado para a máquina (exceção vira Snackbar de erro "Ação não permitida no estado X").

### 3. `CheckoutApprovedConsumer` — `src/ChinaMarket.Worker.Purchase/Consumers/CheckoutApprovedConsumer.cs`

Mesma infra de 05-02 (lock, sessão, timeout, evidências, retry). Diferenças: processável apenas se `status == CheckoutApproved`; transiciona `CheckoutApproved → Running` com evento `CheckoutStarted`; executa `EnsureLoggedInAsync` (sessão pode ter expirado entre a aprovação e agora) e `AdvanceCheckoutAsync`.

```csharp
public async Task RunCheckoutAsync(Guid orderId, CancellationToken ct)
{
    var order = await LoadAsync(orderId, ct);
    if (order.Status != OrderStatus.CheckoutApproved) { log.LogInformation("Pedido {Id} em {S}: CheckoutApproved duplicado ignorado", orderId, order.Status); return; }
    /* timeout, sessão, lock, contexto, tracing — idêntico ao PurchaseOrchestrator.RunAsync (extrair método PrepareAsync) */
    await tx.TransitionAsync(orderId, OrderStatus.Running, OrderSteps.CheckoutStarted, "Retomando sessão para checkout assistido", ct: token);
    try
    {
        await flow.EnsureLoggedInAsync(pctx);
        var result = await flow.AdvanceCheckoutAsync(pctx);
        if (result.StopsAtQuote)
        {   // Rakumart: volta a CheckoutApproved e aguarda o watcher (05-05)
            await tx.TransitionAsync(orderId, OrderStatus.CheckoutApproved, OrderSteps.QuoteSent, "Aguardando cotação da Rakumart", result.ScreenshotUrl, ct: ct);
            return;
        }
        await tx.TransitionAsync(orderId, OrderStatus.AwaitingPayment, OrderSteps.AwaitingPayment,
            $"Checkout pronto. Total {result.TotalOrig:F2}{(result.ShippingOrig is { } s ? $" (frete {s:F2})" : "")}. Conclua o pagamento manualmente: {result.PaymentPageUrl}",
            result.ScreenshotUrl, new { result.PaymentPageUrl, result.TotalOrig, result.ShippingOrig }, ct: ct);
        await notifier.NotifyAsync(orderId, NotificationKind.AwaitingPayment, $"Pedido {orderId:N} aguardando pagamento: {result.TotalOrig:F2}", ct);
        await states.SaveAsync(session.Id, await bctx.StorageStateAsync(), ct);   // o usuário pode abrir o mesmo carrinho logado no seu navegador? Não — sessões são distintas; ver Riscos.
    }
    catch (/* mesmos catches de 05-02 */) { }
}
```

Nota sobre 05-01: a transição `Running → CheckoutApproved` **não** está na matriz. Para o caso Rakumart (`StopsAtQuote`), **adicionar** a aresta `Running → CheckoutApproved` ao `OrderStateMachine` e ao teste `Expected` (passa a ter 25 arestas) — justificativa: "fluxo de cotação devolve o pedido ao estado de aguardo". Atualizar 05-01 quando este spec for implementado.

### 4. `AliExpressPurchaseFlow.AdvanceCheckoutAsync` — para **antes** do pagamento

Seletores (`selectors.aliexpress.json`, seção `checkout` — **hipótese a validar**):

```json
{
  "checkout": {
    "cartCheckoutButton": { "role": "button", "nameRegex": "Comprar|Finalizar compra|Buy|Check out" },
    "itemCheckbox":       { "css": "[class*='cart-product'] input[type='checkbox'], [class*='cart-product'] [role='checkbox']" },
    "addressBlock":       { "css": "[class*='address'], [data-pl='address']" },
    "addressName":        { "css": "[class*='address'] [class*='name'], [class*='address'] b" },
    "shippingOption":     { "css": "[class*='shipping'] [role='radio'], [class*='logistics'] [role='radio'], [class*='shipping-option']" },
    "shippingSelectedClass": "selected",
    "orderTotal":         { "css": "[class*='total'] [class*='price'], [class*='summary'] [class*='total']" },
    "shippingTotal":      { "css": "[class*='summary'] :text('Frete') ~ *, [class*='shipping-fee']" },
    "paymentSection":     { "css": "[class*='payment'], [data-pl='payment']" },
    "forbiddenPayButtons": { "role": "button", "nameRegex": "Pagar agora|Pay now|Confirmar e pagar|Place order|Fazer pedido|Concluir compra|Finalizar pedido" }
  }
}
```

```csharp
public async Task<CheckoutResult> AdvanceCheckoutAsync(PurchaseContext c)
{
    var page = c.Page; var id = c.Order.Id;
    await page.GotoAsync(C.Raw("url"), new() { WaitUntil = WaitUntilState.NetworkIdle });
    await popups.DismissAllAsync(page, Platform, c.Ct);
    var row = await cartVerifier.LocateRowAsync(c) ?? throw new SelectorPurchaseException(OrderSteps.CheckoutStarted, "item não está mais no carrinho");
    await EnsureOnlyRowCheckedAsync(page, row);                                  // igual a 05-05 §4
    await sel.Resolve(page, K["cartCheckoutButton"]).First.ClickAsync();
    await page.WaitForURLAsync(new Regex("confirm|checkout|placeorder|trade", RegexOptions.IgnoreCase), new() { Timeout = 30_000 });
    await popups.DismissAllAsync(page, Platform, c.Ct);

    // Endereço: usa o padrão da conta; apenas valida que existe e registra
    var address = sel.Resolve(page, K["addressBlock"]).First;
    if (!await address.IsVisibleAsync(new() { Timeout = 10_000 })) throw new SelectorPurchaseException(OrderSteps.CheckoutStarted, "bloco de endereço ausente — conta sem endereço cadastrado?");
    var addrText = (await address.InnerTextAsync()).Replace("\n", " ");
    await tx.AppendEventAsync(id, OrderSteps.CheckoutStarted, $"Endereço: {Mask(addrText)}", await evidence.ScreenshotAsync(page, id, OrderSteps.CheckoutStarted, c.Ct), ct: c.Ct);

    // Frete: escolhe a opção mais barata cujo nome bata com Purchase:AliExpress:PreferredShipping (default: qualquer)
    var options = sel.Resolve(page, K["shippingOption"]);
    if (await options.CountAsync() > 1) await shipping.ChooseAsync(page, options, opt.Value.AliExpress.PreferredShipping, c.Ct);

    await paymentGuard.AssertNotOnPaymentFinalStepAsync(page);                  // ver Tarefa 5
    var total = PriceParser.Parse(await sel.Resolve(page, K["orderTotal"]).First.InnerTextAsync(), c.Product.Currency);
    decimal? ship = await TryParseAsync(page, K["shippingTotal"], c.Product.Currency);
    var shot = await evidence.ScreenshotAsync(page, id, OrderSteps.AwaitingPayment, c.Ct);
    await tx.AppendEventAsync(id, OrderSteps.AwaitingPayment, $"Checkout preparado (total {total:F2}). Bot parou antes do pagamento.", shot, ct: c.Ct);
    return new CheckoutResult(page.Url, shot, total, ship);
}
```

**Limite do bot**: a última ação é a seleção de frete. O bot não preenche cartão, não escolhe PIX, não clica em nenhum botão de `forbiddenPayButtons`. A URL retornada é a do checkout — como a sessão do bot é distinta da do usuário, a UI orienta: "Abra o AliExpress na sua conta (mesmo login) → o carrinho está preparado" ou, em modo headed/VNC, "Conclua o pagamento no navegador do worker". Ver Riscos.

### 5. `PaymentGuard` — guard-rail em runtime e em build

`src/ChinaMarket.Worker.Purchase/Safety/PaymentGuard.cs`:

```csharp
public sealed class PaymentGuard(SelectorCatalog sel, ILogger<PaymentGuard> log)
{
    /// Lança se a página atual já é a etapa final de pagamento (cartão/PIX) — o bot nunca deve chegar aqui.
    public async Task AssertNotOnPaymentFinalStepAsync(IPage page)
    {
        if (Regex.IsMatch(page.Url, "pay|payment|cashier|pix", RegexOptions.IgnoreCase) && !Regex.IsMatch(page.Url, "checkout|confirm", RegexOptions.IgnoreCase))
            throw new PaymentBoundaryException($"URL de pagamento alcançada: {page.Url}");
        var card = page.Locator("input[autocomplete='cc-number'], input[name*='cardNumber' i], iframe[src*='cashier']");
        if (await card.CountAsync() > 0) throw new PaymentBoundaryException("Campo de cartão visível — fronteira de pagamento violada");
    }
}
public sealed class PaymentBoundaryException(string msg) : PurchaseException(msg);
```

`PaymentBoundaryException` é tratada no orquestrador como `Failed(level=Error)` + alerta `Critical` + DLQ, e o pedido **nunca** avança para `AwaitingPayment` a partir dela. Adicionalmente, `ILocator` wrapper `SafeLocator.ClickAsync` (Scraping.Core) verifica o `accessible name` do elemento contra `forbiddenPayButtons` antes de qualquer clique no `Worker.Purchase` — um `Roslyn Analyzer` é excessivo; o teste estático de 05-08 (`grep` por `forbiddenPayButtons` + `ClickAsync`) e o wrapper bastam.

### 6. `PaymentVerifier` (opcional, recomendado)

Hangfire `payment-verifier` a cada 60 min publica `PaymentVerificationRequested` para pedidos em `AwaitingPayment` há mais de 30 min. Consumer abre "Meus pedidos" do fornecedor (seção `orders` dos JSONs), procura pedido com título/qty compatíveis e status "Pago/Aguardando envio"; se encontrar, grava evento `Completed? "Pedido localizado como pago no site — confirme"` (`level=Ok`, payload com número) e notifica; **não** transiciona sozinho — o humano clica "Marcar pago" (reduz falso positivo). Parametrizável: `Purchase:AutoCompleteOnVerifiedPayment=false`.

### 7. Cancelamento e limpeza

`PurchaseCancelRequestedConsumer`: (a) se há execução em andamento no processo (`InMemoryCancelRegistry`), cancela o token; (b) se `ClearCart`, adquire lock/sessão e chama `flow.ClearCartAsync` (best-effort, timeout 2 min); registra evento `Cancelled "Carrinho limpo"` ou `warn "Não foi possível limpar o carrinho — limpe manualmente"`. Rakumart com cotação já enviada: evento orienta cancelar no site (05-05 §6).

## Critérios de aceite

- **Given** pedido `AddedToCart`, **When** `ApproveCheckoutAsync`, **Then** status `CheckoutApproved`, evento com usuário, mensagem `CheckoutApproved` publicada.
- **Given** pedido `Running`, **When** `ApproveCheckoutAsync`, **Then** `InvalidOrderTransitionException`, nada publicado.
- **Given** `CheckoutApproved` AliExpress, **When** o consumer roda, **Then** `Running` → seleção do item → checkout → endereço validado → frete escolhido → `AwaitingPayment` com `PaymentPageUrl`, total e screenshot; nenhum clique em botão de pagamento; notificação enviada.
- **Given** página de checkout exibe campo de cartão antes do esperado, **When** `PaymentGuard` roda, **Then** `PaymentBoundaryException` → `Failed` + alerta crítico; status nunca chega a `AwaitingPayment`.
- **Given** `AwaitingPayment`, **When** `MarkPaidAsync(n°)`, **Then** `Completed` com número externo no payload.
- **Given** `PriceChanged`, **When** `ReapprovePriceAsync`, **Then** `unit_price_orig` do item atualizado com o preço observado, status `Running`, `PurchaseReapproved` publicado e o worker reexecuta `AddToCartAsync` (idempotente: item já no carrinho).
- **Given** `Running` com worker ativo, **When** `CancelAsync`, **Then** status `Cancelled`, worker interrompe em ≤ 5 s, carrinho limpo, sessão liberada.
- **Given** `Failed`, **When** `RetryAsync`, **Then** `Queued` e `PurchaseRequested` republicado.
- **Given** `CheckoutApproved` Rakumart, **When** consumer roda, **Then** cotação enviada e status volta a `CheckoutApproved` (aguardando watcher).

## Testes

- `OrderServiceActionsTests` (Postgres Testcontainers + `IPublishEndpoint` fake): cada método em estado válido e inválido; `ReapprovePriceAsync` atualiza preço do item a partir do último `PriceMismatch`.
- `CheckoutApprovedConsumerTests` (Playwright + fixtures `aliexpress-cart.html`, `aliexpress-checkout.html` com endereço, 2 fretes e botão "Pagar agora"; `aliexpress-checkout-cardform.html` para o guard): fluxo feliz termina em `AwaitingPayment`; botão "Pagar agora" permanece sem evento `click` (fixture registra cliques em `window.__clicks`); guard dispara no cardform.
- `PaymentGuardTests`: URLs e DOMs positivos/negativos.
- `CancelFlowTests`: cancelamento durante `Task.Delay` no flow fake interrompe em < 5 s; `ClearCartAsync` chamado quando `ClearCart=true`.

## Definition of Done

- [ ] Mensagens novas em Core; `OrderService` com os 6 métodos, todos via `IOrderTransitioner`.
- [ ] `CheckoutApprovedConsumer` + `PurchaseReapproved` reutilizando `PurchaseOrchestrator` (método `PrepareAsync` extraído).
- [ ] `AliExpressPurchaseFlow.AdvanceCheckoutAsync` para após frete; seção `checkout` no JSON; `forbiddenPayButtons` documentado.
- [ ] `PaymentGuard` + `PaymentBoundaryException` + `SafeLocator`.
- [ ] Aresta `Running → CheckoutApproved` adicionada a 05-01 (teste atualizado para 25).
- [ ] `PurchaseCancelRequestedConsumer` com interrupção e limpeza de carrinho.
- [ ] `PaymentVerifier` registrado (flag `AutoCompleteOnVerifiedPayment=false`).
- [ ] Testes verdes; fixture prova ausência de clique em "Pagar agora".

## Riscos e observações

- **Sessão do bot ≠ sessão do usuário**: o carrinho do AliExpress é por conta, não por navegador — se o usuário logar na **mesma conta de bot** no seu navegador, verá o carrinho preparado e conclui o pagamento; porém login simultâneo pode invalidar o `storageState` do bot (detectado em 05-03 e relogado). Alternativa: VNC no worker headed. Documentar os dois caminhos no runbook `docs/runbooks/pagamento-manual.md` e deixar o usuário escolher por plataforma (`Purchase:PaymentHandoff = SameAccount | Vnc`).
- **Checkout do AliExpress pode pular direto ao cashier**: alguns fluxos "Comprar agora" abrem o pagamento imediatamente; por isso o bot vai pelo **carrinho** (botão de checkout do carrinho) e o `PaymentGuard` verifica URL/DOM antes de declarar `AwaitingPayment`.
- **Reaprovação de preço reexecuta add-to-cart**: pode parecer redundante, mas garante que o preço final gravado corresponde ao que está no carrinho; a idempotência de carrinho (05-04 §7) evita duplicar.
- **Marcar pago sem verificar**: aceitável (app interna); o `PaymentVerifier` reduz erro humano mas nunca substitui a confirmação.
- **Timeout de 15 min no checkout**: suficiente para endereço/frete; espera humana não entra aqui (o humano age depois).

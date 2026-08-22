# 05 — Bot Rakumart: carrinho, envio para cotação e `RakumartQuoteWatcher`

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot |
| Depende de | 05-02, 05-03, 05-04 (componentes reutilizados: `PopupDismisser`, `PriceToleranceChecker`, `CartVerifier` base), 01-04 (scraper Rakumart), 00-03 (Hangfire) |
| Estimativa | 4d |
| Status | todo |

## Objetivo

Implementar `RakumartPurchaseFlow` respeitando o modelo de **agente de compras** da Rakumart: o bot adiciona o item ao carrinho, verifica preço/quantidade, e — em vez de checkout direto — **envia o carrinho para cotação** (parada obrigatória). Um job Hangfire recorrente (`RakumartQuoteWatcher`, a cada 30 min) acompanha a cotação na área "Meus pedidos" da conta e, quando a equipe Rakumart liberar o pagamento (preço final + frete internacional + taxa de serviço), transiciona o pedido para `AwaitingPayment` e notifica o usuário. O bot **nunca** paga.

## Contexto (arquitetura)

- §4.4 Rakumart: "o carrinho gera uma **cotação** que a equipe Rakumart confirma (preço final, frete internacional, taxa de serviço). O bot deve parar em 'Enviar pedido para cotação' e um job de polling (`RakumartQuoteWatcher`) acompanha o status da cotação e notifica quando o pagamento é liberado."
- §4.1 passos 23–31 (mesmo fluxo de carrinho do AliExpress) e §4.2 (máquina de estados). Neste fornecedor, o passo "Aprovar checkout" (05-06) significa "enviar para cotação"; a transição `CheckoutApproved → AwaitingPayment` é feita pelo watcher (atalho previsto em 05-01).
- §4.3: evidências por passo; timeout de 15 min (a cotação pode levar horas/dias — por isso o acompanhamento é por job, não pelo consumer).
- §5.2 Rakumart: baixa agressividade, sessão única com IP fixo; considerar API/planilha oficial (risco/mitigação).
- §1.1: Hangfire roda dentro do app Blazor (Web), mas o watcher precisa de Playwright → o job Hangfire apenas **publica** `RakumartQuoteCheckRequested` e o Worker.Purchase executa.

## Escopo

**Dentro**
- `RakumartPurchaseFlow.AddToCartAsync` / `AdvanceCheckoutAsync` (= enviar para cotação) / `ClearCartAsync`.
- Tabela `rakumart_quote` + entidade; `RakumartQuoteWatcher` (Hangfire recorrente no Web → mensagem → `RakumartQuoteCheckConsumer` no worker).
- `selectors.rakumart.json` seções `product`, `cart`, `quote`, `orders`.
- Notificação via `INotifier` (Snackbar/Telegram — infra em 05-07).

**Fora**
- Pagamento (humano), login (05-03), UI (05-07).

## Tarefas

### 1. Modelo de dados — migration `Phase5_RakumartQuote`

```sql
CREATE TABLE rakumart_quote (
    id                 BIGSERIAL PRIMARY KEY,
    purchase_order_id  UUID NOT NULL UNIQUE REFERENCES purchase_order(id),
    external_quote_id  VARCHAR(64),                 -- nº do pedido/cotação exibido pela Rakumart
    status             VARCHAR(30) NOT NULL,        -- Sent | UnderReview | Released | Rejected | Expired
    product_total_brl  NUMERIC(12,2),
    service_fee_brl    NUMERIC(12,2),
    intl_shipping_brl  NUMERIC(12,2),
    grand_total_brl    NUMERIC(12,2),
    quote_url          TEXT,
    last_checked_at    TIMESTAMPTZ,
    released_at        TIMESTAMPTZ,
    raw_payload        JSONB
);
CREATE INDEX ix_rakumart_quote_pending ON rakumart_quote(status) WHERE status IN ('Sent','UnderReview');
```

Entidade `RakumartQuote` em `Core/Entities`, enum `RakumartQuoteStatus`, `DbSet<RakumartQuote> RakumartQuotes`.

### 2. Seletores — `selectors.rakumart.json` (**hipótese a validar** — site pt-BR, SPA Vue segundo o scraper 01-04)

```json
{
  "popups": [ { "role": "button", "nameRegex": "Fechar|Entendi|OK" }, { "css": ".el-dialog__headerbtn, .el-message-box__close, .el-notification__closeBtn" } ],
  "product": {
    "title":        { "css": "h1, .product-title, .goods-title" },
    "price":        { "css": ".price, .goods-price, [class*='price']" },
    "skuGroup":     { "css": ".sku-item, .goods-sku .sku-row, [class*='sku']" },
    "skuOption":    { "css": ".sku-value, .sku-item span, li" },
    "skuSelectedClass": "active",
    "qtyInput":     { "css": ".el-input-number input, input[type='number']" },
    "addToCart":    { "role": "button", "nameRegex": "Adicionar ao carrinho|Adicionar" },
    "addToCartToast": { "css": ".el-message--success, :text('adicionado')" }
  },
  "cart": {
    "url":        "https://www.rakumart.com.br/cart",
    "item":       { "css": ".cart-item, .cart-goods, [class*='cart'] tr" },
    "itemTitle":  { "css": ".goods-title, a[title]" },
    "itemPrice":  { "css": ".price, [class*='price']" },
    "itemQty":    { "css": ".el-input-number input" },
    "itemCheckbox": { "css": ".el-checkbox__input, input[type='checkbox']" },
    "itemRemove": { "role": "button", "nameRegex": "Excluir|Remover" },
    "sendToQuote": { "role": "button", "nameRegex": "Enviar para cotação|Solicitar cotação|Fazer pedido" }
  },
  "quote": {
    "confirmDialogOk": { "role": "button", "nameRegex": "Confirmar|Enviar|OK" },
    "successIndicator": { "css": ":text('cotação enviada'), :text('pedido enviado'), .el-result__title" },
    "orderNumber":  { "css": ":text-matches('(Nº|N°|Número)\\s*(do pedido|da cotação)', 'i') ~ *, .order-no, [class*='order-number']" }
  },
  "orders": {
    "url":          "https://www.rakumart.com.br/user/orders",
    "row":          { "css": ".order-item, .el-table__row, [class*='order-card']" },
    "rowNumber":    { "css": ".order-no, [class*='order-number'], td:nth-child(1)" },
    "rowStatus":    { "css": ".status, .el-tag, [class*='status']" },
    "rowTotal":     { "css": ".total, [class*='total']" },
    "statusReleased": "Aguardando pagamento|Pagamento liberado|Cotação concluída|Pendente de pagamento",
    "statusReview":   "Em cotação|Em análise|Aguardando cotação",
    "statusRejected": "Cancelado|Recusado|Indisponível",
    "detailLink":   { "role": "link", "nameRegex": "Detalhes|Ver pedido" },
    "detailServiceFee": { "css": ":text('Taxa de serviço') ~ *, [class*='service-fee']" },
    "detailIntlShipping": { "css": ":text('Frete internacional') ~ *, [class*='shipping']" },
    "detailGrandTotal": { "css": ":text('Total') ~ *, [class*='grand-total']" },
    "payButton":    { "role": "button", "nameRegex": "Pagar|Efetuar pagamento" }
  }
}
```

O `payButton` existe **apenas para detecção** (sinal de "liberado"); o teste de segurança (05-08) garante que nenhum código chama `.ClickAsync()` sobre ele.

### 3. `RakumartPurchaseFlow.AddToCartAsync` — `src/ChinaMarket.Worker.Purchase/Flows/RakumartPurchaseFlow.cs`

Reaproveita `PopupDismisser`, a lógica genérica de `VariantSelector` (parametrizada por `SelectorSection` — extrair `GenericVariantSelector` de 05-04 com a versão AliExpress herdando) e `CartVerifier` genérico. Diferenças:

- Não há "Enviar de" (tudo sai da China via armazém Rakumart).
- Preço na Rakumart é em BRL já com câmbio do agente; `supplier_product.currency = "BRL"` → comparação direta com `unit_price_orig`. Se o scraper gravou CNY, converter com `fx_rate_locked` do pedido antes de comparar e registrar no payload.
- Rakumart exige frequentemente **quantidade mínima (MOQ)** por variação; se o input recusar (`min` attr), lançar `SelectorPurchaseException(QtySet, "qty < MOQ da variação")` — o `OrderService.CreateAsync` já valida MOQ do produto, mas a variação pode ter MOQ próprio.

```csharp
public async Task<CartResult> AddToCartAsync(PurchaseContext c)
{
    await throttle.WaitAsync("rakumart.com.br", c.Ct);
    var resp = await c.Page.GotoAsync(c.Product.Url, new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 45_000 });
    if (blocks.Inspect(resp, await c.Page.ContentAsync()) != BlockSignal.None) throw new TransientPurchaseException("Bloqueio na página do produto Rakumart");
    await popups.DismissAllAsync(c.Page, Platform, c.Ct);
    await tx.AppendEventAsync(c.Order.Id, OrderSteps.ProductOpened, await c.Page.TitleAsync(), await evidence.ScreenshotAsync(c.Page, c.Order.Id, OrderSteps.ProductOpened, c.Ct), ct: c.Ct);

    if (await cartVerifier.TryFindExistingAsync(c) is { } existing) return existing;   // idempotência de retry (05-04 §7)

    await variants.SelectAsync(c);                                                        // GenericVariantSelector com seção product de rakumart
    var qty = sel.Resolve(c.Page, P["qtyInput"]).First;
    var min = int.TryParse(await qty.GetAttributeAsync("min"), out var m) ? m : 1;
    if (c.Item.Qty < min) throw new SelectorPurchaseException(OrderSteps.QtySet, $"qty {c.Item.Qty} < MOQ da variação {min}");
    await qty.FillAsync(c.Item.Qty.ToString()); await qty.PressAsync("Tab");
    await tx.AppendEventAsync(c.Order.Id, OrderSteps.QtySet, $"Quantidade {c.Item.Qty}", ct: c.Ct);

    await sel.Resolve(c.Page, P["addToCart"]).First.ClickAsync();
    await sel.Resolve(c.Page, P["addToCartToast"]).First.WaitForAsync(new() { Timeout = 10_000 });
    await tx.AppendEventAsync(c.Order.Id, OrderSteps.AddedToCart, "Item adicionado", await evidence.ScreenshotAsync(c.Page, c.Order.Id, OrderSteps.AddedToCart, c.Ct), ct: c.Ct);
    return await cartVerifier.VerifyAsync(c);   // → CartResult ou PriceMismatchException
}
```

O orquestrador grava `AddedToCart` com a mensagem "Carrinho verificado — aguardando aprovação para **enviar para cotação**" (texto específico por plataforma via `flow.ApprovalPrompt`; adicionar `string ApprovalPrompt { get; }` a `IPurchaseFlow`).

### 4. `AdvanceCheckoutAsync` = enviar para cotação

Chamado pelo `CheckoutApprovedConsumer` (05-06) após o usuário aprovar:

```csharp
public async Task<CheckoutResult> AdvanceCheckoutAsync(PurchaseContext c)
{
    var page = c.Page; var id = c.Order.Id;
    await page.GotoAsync(C.Raw("url"), new() { WaitUntil = WaitUntilState.NetworkIdle });
    await popups.DismissAllAsync(page, Platform, c.Ct);
    var row = await cartVerifier.LocateRowAsync(c) ?? throw new SelectorPurchaseException(OrderSteps.CheckoutStarted, "item sumiu do carrinho");
    var cb = row.Locator(C["itemCheckbox"].Css!).First;
    if (await cb.IsCheckedAsync() == false) await cb.ClickAsync();
    // Garante que SOMENTE a linha do pedido está marcada (carrinho pode ter resíduos)
    var allRows = page.Locator(C["item"].Css!);
    for (var i = 0; i < await allRows.CountAsync(); i++)
    {
        var other = allRows.Nth(i).Locator(C["itemCheckbox"].Css!).First;
        if (await other.IsCheckedAsync() && !await IsSameRowAsync(allRows.Nth(i), row)) await other.ClickAsync();
    }
    await tx.AppendEventAsync(id, OrderSteps.CheckoutStarted, "Item selecionado para cotação", await evidence.ScreenshotAsync(page, id, OrderSteps.CheckoutStarted, c.Ct), ct: c.Ct);

    await sel.Resolve(page, C["sendToQuote"]).First.ClickAsync();
    var confirm = sel.Resolve(page, Q["confirmDialogOk"]).First;
    if (await confirm.IsVisibleAsync(new() { Timeout = 3_000 })) await confirm.ClickAsync();
    await sel.Resolve(page, Q["successIndicator"]).First.WaitForAsync(new() { Timeout = 20_000 });

    var number = await TryReadAsync(page, Q["orderNumber"]);
    var shot = await evidence.ScreenshotAsync(page, id, OrderSteps.QuoteSent, c.Ct);
    await quotes.UpsertAsync(id, new RakumartQuote { Status = RakumartQuoteStatus.Sent, ExternalQuoteId = number, QuoteUrl = page.Url, LastCheckedAt = DateTimeOffset.UtcNow }, c.Ct);
    await tx.AppendEventAsync(id, OrderSteps.QuoteSent, $"Cotação enviada{(number is null ? "" : $" — nº {number}")}. Aguardando equipe Rakumart.", shot, ct: c.Ct);
    return new CheckoutResult(page.Url, shot, TotalOrig: 0m, ShippingOrig: null) { StopsAtQuote = true };
}
```

`CheckoutResult` ganha `bool StopsAtQuote`. O `CheckoutApprovedConsumer` (05-06), quando `StopsAtQuote == true`, **não** transiciona para `AwaitingPayment`; o pedido permanece em `CheckoutApproved` com evento `QuoteSent` até o watcher liberar. A UI (05-07) mostra "Aguardando cotação Rakumart" com o timestamp do último check.

### 5. `RakumartQuoteWatcher` — Hangfire (Web) + consumer (Worker)

`src/ChinaMarket.Web/Jobs/RakumartQuoteWatcherJob.cs`:

```csharp
public sealed class RakumartQuoteWatcherJob(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus)
{
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public async Task RunAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var pending = await db.RakumartQuotes.AsNoTracking()
            .Where(q => q.Status == RakumartQuoteStatus.Sent || q.Status == RakumartQuoteStatus.UnderReview)
            .Join(db.PurchaseOrders, q => q.PurchaseOrderId, o => o.Id, (q, o) => new { q.PurchaseOrderId, o.Status })
            .Where(x => x.Status == OrderStatus.CheckoutApproved)
            .Select(x => x.PurchaseOrderId).ToListAsync(ct);
        if (pending.Count > 0) await bus.Publish(new RakumartQuoteCheckRequested(pending), ct);
    }
}
// Program.cs (Web): RecurringJob.AddOrUpdate<RakumartQuoteWatcherJob>("rakumart-quote-watcher", j => j.RunAsync(CancellationToken.None), "*/30 * * * *");
```

`src/ChinaMarket.Worker.Purchase/Consumers/RakumartQuoteCheckConsumer.cs` (endpoint `purchase-quote-check`, `PrefetchCount=1`, mesmo lock `lock:purchase:rakumart:{account}` — se ocupado por uma compra, reagenda em 5 min):

```csharp
public async Task Consume(ConsumeContext<RakumartQuoteCheckRequested> ctx)
{
    var session = await sessions.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Purchase, ctx.CancellationToken);
    await using var handle = await locks.TryAcquireAsync("rakumart", session.PlatformAccountId.ToString(), ctx.CancellationToken)
        ?? throw new TransientPurchaseException("Conta ocupada");
    await using var bctx = await ctxFactory.CreateContextAsync(await browsers.GetAsync(ctx.CancellationToken), session, ctx.CancellationToken);
    var page = await bctx.NewPageAsync();
    await loginStep.ExecuteAsync(new PurchaseContext(/* pedido fictício de sessão */), rakumartLogin);   // reusa 05-03; CAPTCHA aqui → evento warn + sai
    await page.GotoAsync(O.Raw("url"), new() { WaitUntil = WaitUntilState.NetworkIdle });

    foreach (var orderId in ctx.Message.OrderIds)
    {
        var quote = await quotes.GetAsync(orderId, ctx.CancellationToken);
        var row = page.Locator(O["row"].Css!).Filter(new() { HasText = quote.ExternalQuoteId ?? "" });
        if (quote.ExternalQuoteId is null || await row.CountAsync() == 0) { await quotes.TouchAsync(orderId, "não localizado na lista", ctx.CancellationToken); continue; }

        var statusText = (await row.First.Locator(O["rowStatus"].Css!).First.InnerTextAsync()).Trim();
        var shot = await evidence.ScreenshotAsync(page, orderId, OrderSteps.QuoteReleased, ctx.CancellationToken);
        if (Regex.IsMatch(statusText, O.Raw("statusReleased"), RegexOptions.IgnoreCase))
        {
            await row.First.Locator(O["detailLink"].Css ?? "a").First.ClickAsync();
            var totals = await ReadTotalsAsync(page);                       // service fee, frete intl, total — PriceParser BRL
            var detailShot = await evidence.ScreenshotAsync(page, orderId, OrderSteps.QuoteReleased, ctx.CancellationToken);
            await quotes.MarkReleasedAsync(orderId, totals, page.Url, ctx.CancellationToken);
            await tx.TransitionAsync(orderId, OrderStatus.AwaitingPayment, OrderSteps.QuoteReleased,
                $"Cotação liberada: produtos {totals.Product:C} + serviço {totals.Fee:C} + frete intl {totals.Shipping:C} = {totals.Grand:C}. Pague manualmente em {page.Url}",
                detailShot, new { totals, paymentUrl = page.Url }, EventLevel.Ok, ctx.CancellationToken);
            await notifier.NotifyAsync(orderId, NotificationKind.AwaitingPayment, $"Rakumart liberou a cotação do pedido {orderId:N}: {totals.Grand:C}", ctx.CancellationToken);
            await page.GoBackAsync();
        }
        else if (Regex.IsMatch(statusText, O.Raw("statusRejected"), RegexOptions.IgnoreCase))
        {
            await quotes.SetStatusAsync(orderId, RakumartQuoteStatus.Rejected, ctx.CancellationToken);
            await tx.TransitionAsync(orderId, OrderStatus.Cancelled, OrderSteps.Cancelled, $"Cotação recusada pela Rakumart: '{statusText}'", shot, level: EventLevel.Error, ct: ctx.CancellationToken);
            await notifier.NotifyAsync(orderId, NotificationKind.Failed, "Rakumart recusou a cotação", ctx.CancellationToken);
        }
        else
        {
            await quotes.SetStatusAsync(orderId, RakumartQuoteStatus.UnderReview, ctx.CancellationToken);
            await tx.AppendEventAsync(orderId, OrderSteps.QuoteSent, $"Cotação ainda em análise: '{statusText}'", ct: ctx.CancellationToken);
        }
    }
    await sessions.ReleaseAsync(session, SessionOutcome.Ok, CancellationToken.None);
}
```

Comparação do total da cotação: se `totals.Grand` > `est_total_brl × (1 + PriceTolerancePct/100)`, a mensagem inclui "**Atenção:** total acima do estimado (+X%)" e `level = Warn` — o usuário decide pagar ou cancelar. Não há `PriceChanged` aqui porque o pedido já passou da aprovação de carrinho; o ponto de decisão é o próprio pagamento manual.

Expiração: cotações em `Sent/UnderReview` há mais de `Purchase:Rakumart:QuoteExpiryDays` (default 7) viram `Expired` e o pedido `Cancelled` com evento explicativo (Hangfire, mesmo job).

### 6. `ClearCartAsync`

Igual ao AliExpress com seletores Rakumart. Se a cotação já foi enviada (`rakumart_quote.status != null`), a limpeza do carrinho não basta: registrar evento `warn` "Cotação já enviada — cancelar manualmente na Rakumart em {quote_url}" e notificar.

## Critérios de aceite

- **Given** produto Rakumart com variação e qty ≥ MOQ, **When** `AddToCartAsync`, **Then** eventos `ProductOpened, VariantSelected, QtySet, AddedToCart, CartVerified` e `AddedToCart` com prompt "enviar para cotação".
- **Given** qty < `min` do input, **When** define quantidade, **Then** `SelectorPurchaseException` → `Failed` com mensagem de MOQ.
- **Given** pedido `CheckoutApproved`, **When** `AdvanceCheckoutAsync`, **Then** somente a linha do pedido fica marcada, botão "Enviar para cotação" clicado, `rakumart_quote(status=Sent, external_quote_id)` criada, evento `QuoteSent`; status permanece `CheckoutApproved`.
- **Given** cotação `Sent` e lista de pedidos mostra "Aguardando pagamento", **When** o watcher roda, **Then** totais lidos, `rakumart_quote.status=Released`, pedido → `AwaitingPayment` com `paymentUrl` no payload, notificação enviada, **nenhum clique em `payButton`**.
- **Given** status "Em cotação", **When** watcher roda, **Then** `UnderReview`, evento informativo, sem transição.
- **Given** status "Cancelado", **When** watcher roda, **Then** pedido `Cancelled` e notificação.
- **Given** lock de compra ocupado, **When** watcher roda, **Then** mensagem reagendada sem erro no pedido.
- **Given** cotação com 8 dias em `UnderReview`, **When** job roda, **Then** `Expired` + `Cancelled`.

## Testes

- `RakumartFlowTests` (Playwright + fixtures `rakumart-product.html`, `rakumart-cart.html` com 2 linhas e checkboxes, `rakumart-quote-success.html`, `rakumart-orders.html` com 3 status distintos, `rakumart-order-detail.html`): cenários acima.
- `RakumartQuoteWatcherJobTests` (Postgres Testcontainers + MassTransit harness): publica só pedidos em `CheckoutApproved` com cotação pendente; expiração.
- `SafetyTests` (05-08): `grep` estático garante que `payButton` nunca é usado com `ClickAsync`.
- `QuoteTotalsParserTests`: "R$ 1.234,56" → 1234.56m; ausência de frete → null.

## Definition of Done

- [ ] Migration `Phase5_RakumartQuote`, entidade e `DbSet`.
- [ ] `RakumartPurchaseFlow` keyed `PlatformCode.Rakumart`; `IPurchaseFlow.ApprovalPrompt`; `CheckoutResult.StopsAtQuote`.
- [ ] `selectors.rakumart.json` com seções `popups`, `product`, `cart`, `quote`, `orders`; todos marcados como hipótese no runbook até validação manual.
- [ ] `RakumartQuoteWatcherJob` recorrente `*/30 * * * *` registrado e visível no `/hangfire`.
- [ ] `RakumartQuoteCheckConsumer` com lock, login reaproveitado, transições `AwaitingPayment`/`Cancelled`.
- [ ] Notificações via `INotifier` em liberação/recusa.
- [ ] Testes verdes; nenhum `ClickAsync` sobre `payButton`.

## Riscos e observações

- **Seletores e textos de status são hipóteses fortes**: a Rakumart é um site de agente com poucos bots; priorizar uma sessão manual gravada com `Tracing` para fixar o JSON antes de qualquer compra real. Considerar pedir à Rakumart uma API/planilha de status de pedidos (§5.2) — eliminaria o watcher.
- **Cotação altera quantidade/variação** (estoque do fornecedor chinês): o watcher compara `product_total_brl` com `est_total_brl` e avisa; a decisão final é humana no pagamento.
- **Sessão única compartilhada** entre compra e watcher: o lock evita colisão; se os checks demorarem, aumentar intervalo para 60 min fora do horário comercial chinês.
- **Número da cotação não capturado**: fallback do watcher por título do produto + data (`HasText` do título) com evento `warn` pedindo confirmação manual do número no dashboard (campo editável em 05-07).

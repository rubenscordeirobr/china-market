# 04 — Bot AliExpress: abrir produto, variação, quantidade, carrinho e verificação de preço

| Campo | Valor |
|---|---|
| Fase | 05 — Compra |
| Agente | purchase-bot |
| Depende de | 05-02, 05-03, 01-03 (scraper AliExpress — `product_variant.selector_hint`, `options` JSONB) |
| Estimativa | 4d |
| Status | todo |

## Objetivo

Implementar `AliExpressPurchaseFlow.AddToCartAsync`: navegar até a URL do produto, neutralizar pop-ups de cupom, garantir o "enviar de" correto, selecionar a variação pelo `selector_hint` (fallback por texto das opções), definir a quantidade, adicionar ao carrinho, abrir o carrinho e **verificar** item/quantidade/preço. Comparar o preço unitário atual com `purchase_order_item.unit_price_orig` usando `PurchaseOptions.PriceTolerancePct` (5%): dentro → `CartResult` (orquestrador grava `AddedToCart`); fora → `PriceMismatchException` (→ `PriceChanged`). Cada passo gera `purchase_event` + screenshot.

## Contexto (arquitetura)

- §4.1 passos 23–31: navega até URL → seleciona variação via `selector_hint` → define quantidade → "Adicionar ao carrinho" → abre carrinho e valida → compara preço (tolerância 5%) → `PriceChanged` ou `AddedToCart` + screenshot.
- §4.3: **Trava de câmbio** — reaprovação obrigatória se preço variar > 5%; **Evidências** em cada passo.
- §4.4 AliExpress: "checkout direto. Atenção a pop-ups de cupom, seleção de 'enviar de: China' vs 'Brasil', e à aba de variações que muda DOM por país. Usar seletores por `data-*`/texto e `getByRole`, nunca XPath absoluto."
- §5.2: fixar cookie `aep_usuc_f` (país BR / moeda) — já feito pela `PlaywrightSessionFactory` (01-03); interceptar `runParams` como fonte de preço confiável.
- §2.1: `PRODUCT_VARIANT { sku, options jsonb, price_orig, selector_hint }`; `PURCHASE_ORDER_ITEM { product_variant_id, qty, unit_price_orig }`.

## Escopo

**Dentro**
- `AliExpressPurchaseFlow` (`IPurchaseFlow` keyed `PlatformCode.AliExpress`): `AddToCartAsync` e `ClearCartAsync` (remoção do item — usado por 05-06).
- `PopupDismisser`, `VariantSelector`, `ShipsFromSelector`, `CartVerifier`, `PriceToleranceChecker` (Core, puro).
- `selectors.aliexpress.json` seções `product`, `cart`, `popups`.
- Interceptação de resposta XHR de "add to cart" como confirmação secundária.

**Fora**
- Login (05-03), checkout (05-06), Rakumart (05-05).

## Tarefas

### 1. Verificador de tolerância (puro, em Core) — `src/ChinaMarket.Core/Orders/PriceToleranceChecker.cs`

```csharp
public static class PriceToleranceChecker
{
    public sealed record Result(bool WithinTolerance, decimal DeltaPct, decimal Expected, decimal Actual);

    public static Result Check(decimal expected, decimal actual, decimal tolerancePct)
    {
        if (expected <= 0) throw new ArgumentOutOfRangeException(nameof(expected));
        var delta = Math.Abs(actual - expected) / expected * 100m;
        return new(delta <= tolerancePct, Math.Round(delta, 4), expected, actual);
    }
}
```

Regra: a comparação é **simétrica** (preço menor também conta — pode indicar variação errada). Aumentos menores que a tolerância são aceitos e registrados no payload do evento `CartVerified`.

### 2. Seletores — `selectors.aliexpress.json` (adicionar às seções de 05-03)

```json
{
  "popups": [
    { "role": "button", "nameRegex": "Fechar|Close|×|Agora não|Não, obrigado" },
    { "css": "[class*='coupon'] [class*='close'], .ae-pop-close, [data-role='close'], .next-dialog-close" }
  ],
  "product": {
    "title":           { "css": "h1[data-pl='product-title'], h1" },
    "price":           { "css": "[class*='price--current'], .product-price-value, [data-pl='product-price']" },
    "shipsFromGroup":  { "css": "[class*='sku-item--property']:has-text('Enviar de'), [class*='sku-item--property']:has-text('Ships From')" },
    "shipsFromOption": { "css": "[class*='sku-item--skus'] [role='option'], [class*='sku-item--skus'] div[title], [class*='sku-item--skus'] button" },
    "skuGroup":        { "css": "[class*='sku-item--property']" },
    "skuOption":       { "css": "[class*='sku-item--skus'] > div, [class*='sku-item--skus'] [role='option']" },
    "skuSelectedClass":"selected",
    "qtyInput":        { "css": "[class*='quantity'] input, input[type='number']" },
    "qtyPlus":         { "role": "button", "nameRegex": "\\+|Aumentar|Increase" },
    "addToCart":       { "role": "button", "nameRegex": "Adicionar ao carrinho|Add to cart" },
    "addToCartToast":  { "css": "[class*='addcart--success'], :text('adicionado ao carrinho'), :text('Added to cart')" },
    "addToCartXhr":    "/api/.*addCart|/cart/add|mtop.aliexpress.cart.add"
  },
  "cart": {
    "url":        "https://www.aliexpress.com/p/shoppingcart/index.html",
    "item":       { "css": "[class*='cart-product'], [data-spm*='cart'] [class*='product-item']" },
    "itemTitle":  { "css": "[class*='product-title'], a[title]" },
    "itemSku":    { "css": "[class*='product-sku'], [class*='sku-info']" },
    "itemPrice":  { "css": "[class*='product-price'], [class*='price']" },
    "itemQty":    { "css": "input[type='number'], [class*='quantity'] input" },
    "itemRemove": { "role": "button", "nameRegex": "Remover|Delete|Excluir" }
  }
}
```

> **Hipótese a validar**: classes com hash (`sku-item--property--xyz`) mudam a cada deploy do AliExpress; por isso os seletores usam `[class*=...]` por prefixo estável e texto. Antes de ativar em produção, gravar um HAR/trace de uma compra manual e ajustar o JSON. A URL do carrinho também varia por região (`pt.aliexpress.com/p/shoppingcart`).

### 3. `PopupDismisser` — `src/ChinaMarket.Worker.Purchase/Steps/PopupDismisser.cs`

```csharp
public sealed class PopupDismisser(SelectorCatalog sel)
{
    public async Task DismissAllAsync(IPage page, PlatformCode platform, CancellationToken ct, int maxRounds = 3)
    {
        for (var i = 0; i < maxRounds; i++)
        {
            var closedAny = false;
            foreach (var spec in sel.For(platform).List("popups"))
            {
                var loc = sel.Resolve(page, spec);
                var n = await loc.CountAsync();
                for (var k = 0; k < n; k++)
                {
                    var el = loc.Nth(k);
                    if (!await el.IsVisibleAsync()) continue;
                    try { await el.ClickAsync(new() { Timeout = 2_000, NoWaitAfter = true }); closedAny = true; }
                    catch (PlaywrightException) { /* overlay sumiu sozinho */ }
                }
            }
            if (!closedAny) { await page.Keyboard.PressAsync("Escape"); return; }
            await Task.Delay(Random.Shared.Next(400, 900), ct);
        }
    }
}
```

### 4. `VariantSelector` — `src/ChinaMarket.Worker.Purchase/Steps/AliExpressVariantSelector.cs`

O `selector_hint` gravado pelo scraper (01-03) tem o formato `{"strategy":"sku-prop","props":{"Cor":"Preto","Tamanho":"M"}}` ou `{"strategy":"css","css":"[data-sku-col='14:193']"}`. Estratégia:

```csharp
public sealed class AliExpressVariantSelector(SelectorCatalog sel, IOrderTransitioner tx, EvidenceCapture evidence)
{
    private SelectorSection P => sel.For(PlatformCode.AliExpress).Section("product");

    public async Task SelectAsync(PurchaseContext c)
    {
        var hint = SelectorHint.Parse(c.Variant.SelectorHint);
        if (hint.Strategy == "css")
        {
            var el = c.Page.Locator(hint.Css!);
            if (await el.CountAsync() > 0) { await el.First.ClickAsync(); await AssertSelectedAsync(c, el.First); return; }
        }
        // Fallback: por texto das opções (options JSONB: {"Cor":"Preto","Tamanho":"M"})
        var options = hint.Props ?? JsonSerializer.Deserialize<Dictionary<string, string>>(c.Variant.Options.RootElement.GetRawText())!;
        foreach (var (prop, value) in options)
        {
            if (prop.Equals("Enviar de", StringComparison.OrdinalIgnoreCase) || prop.Equals("Ships From", StringComparison.OrdinalIgnoreCase)) continue;
            var group = c.Page.Locator(P["skuGroup"].Css!).Filter(new() { HasText = prop });
            if (await group.CountAsync() == 0) throw new SelectorPurchaseException(OrderSteps.VariantSelected, $"grupo '{prop}'");
            var option = group.First.Locator(P["skuOption"].Css!)
                .Filter(new() { HasText = value })
                .Or(group.First.Locator($"[title='{value}'], img[alt='{value}']"));
            if (await option.CountAsync() == 0) throw new SelectorPurchaseException(OrderSteps.VariantSelected, $"opção '{value}' de '{prop}'");
            await option.First.ScrollIntoViewIfNeededAsync();
            await option.First.ClickAsync();
            await Task.Delay(Random.Shared.Next(500, 1200), c.Ct);
            await AssertSelectedAsync(c, option.First);
        }
    }

    private async Task AssertSelectedAsync(PurchaseContext c, ILocator option)
    {
        var cls = await option.GetAttributeAsync("class") ?? "";
        var aria = await option.GetAttributeAsync("aria-selected");
        var disabled = await option.GetAttributeAsync("aria-disabled");
        if (disabled == "true") throw new PriceMismatchException(c.Item.UnitPriceOrig, 0, 100); // esgotado → tratado como divergência para revisão humana
        if (!cls.Contains(P.Raw("skuSelectedClass")) && aria != "true")
            throw new SelectorPurchaseException(OrderSteps.VariantSelected, "opção clicada não ficou selecionada");
    }
}
```

Após selecionar, grava `AppendEventAsync(VariantSelected, $"SKU {c.Variant.Sku}: {opções}", screenshot)`. Variação esgotada (`aria-disabled`) deve ser sinalizada explicitamente: crie `VariantUnavailableException : PurchaseException` e mapeie no orquestrador para `PriceChanged` com mensagem "Variação indisponível" (payload `reason=unavailable`) — o usuário decide cancelar.

### 5. `ShipsFromSelector`

`PurchaseOptions.AliExpress.PreferredShipsFrom = ["Brasil", "China"]` (ordem de preferência). Localiza o grupo `shipsFromGroup`; para cada preferência, tenta opção com `HasText`; se nenhuma existir, mantém a default do site e registra evento `warn` "Enviar de não encontrado — usando padrão". Seleção de "Brasil" altera preço e prazo — o `CartVerifier` compara de qualquer forma contra `unit_price_orig`, então uma divergência cai em `PriceChanged` para decisão humana (comportamento desejado).

### 6. Quantidade, adicionar e verificar — `src/ChinaMarket.Worker.Purchase/Flows/AliExpressPurchaseFlow.cs`

```csharp
public async Task<CartResult> AddToCartAsync(PurchaseContext c)
{
    var page = c.Page; var id = c.Order.Id;
    await throttle.WaitAsync("aliexpress.com", c.Ct);
    var resp = await page.GotoAsync(c.Product.Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45_000 });
    if (blocks.Inspect(resp, await page.ContentAsync()) != BlockSignal.None) throw new TransientPurchaseException("Bloqueio na página do produto");
    await popups.DismissAllAsync(page, Platform, c.Ct);
    await tx.AppendEventAsync(id, OrderSteps.ProductOpened, await page.TitleAsync(), await evidence.ScreenshotAsync(page, id, OrderSteps.ProductOpened, c.Ct), ct: c.Ct);

    await shipsFrom.SelectAsync(c);
    await variants.SelectAsync(c);

    var qty = sel.Resolve(page, P["qtyInput"]).First;
    await qty.ClickAsync(new() { ClickCount = 3 });
    await qty.FillAsync(c.Item.Qty.ToString());
    await qty.PressAsync("Tab");
    var applied = int.Parse(await qty.InputValueAsync());
    if (applied != c.Item.Qty) throw new SelectorPurchaseException(OrderSteps.QtySet, $"qty aplicada {applied} ≠ {c.Item.Qty} (limite por pedido?)");
    await tx.AppendEventAsync(id, OrderSteps.QtySet, $"Quantidade {applied}", ct: c.Ct);

    // Confirmação dupla: toast visual OU resposta XHR de addCart
    var xhrTask = page.WaitForResponseAsync(r => Regex.IsMatch(r.Url, P.Raw("addToCartXhr")) && r.Status == 200, new() { Timeout = 15_000 });
    await sel.Resolve(page, P["addToCart"]).First.ClickAsync();
    try { await xhrTask; }
    catch (TimeoutException) { await sel.Resolve(page, P["addToCartToast"]).First.WaitForAsync(new() { Timeout = 8_000 }); }
    await popups.DismissAllAsync(page, Platform, c.Ct);
    await tx.AppendEventAsync(id, OrderSteps.AddedToCart, "Clique em adicionar confirmado", await evidence.ScreenshotAsync(page, id, OrderSteps.AddedToCart, c.Ct), ct: c.Ct);

    return await cartVerifier.VerifyAsync(c);
}
```

### 7. `CartVerifier` — `src/ChinaMarket.Worker.Purchase/Steps/AliExpressCartVerifier.cs`

```csharp
public async Task<CartResult> VerifyAsync(PurchaseContext c)
{
    var page = c.Page; var id = c.Order.Id;
    await page.GotoAsync(C.Raw("url"), new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 45_000 });
    await popups.DismissAllAsync(page, PlatformCode.AliExpress, c.Ct);

    var items = page.Locator(C["item"].Css!);
    var match = items.Filter(new() { HasText = TitleFingerprint(c.Product.TitleRaw) });      // 4 primeiras palavras significativas
    if (await match.CountAsync() == 0) match = items.Filter(new() { Has = page.Locator($"a[href*='{c.Product.ExternalId}']") });
    if (await match.CountAsync() == 0) throw new SelectorPurchaseException(OrderSteps.CartVerified, "item do pedido não encontrado no carrinho");
    if (await match.CountAsync() > 1) await tx.AppendEventAsync(id, OrderSteps.CartVerified, "Mais de uma linha do mesmo produto no carrinho", level: EventLevel.Warn, ct: c.Ct);
    var row = match.First;

    var qty = int.Parse(await row.Locator(C["itemQty"].Css!).First.InputValueAsync());
    var priceText = await row.Locator(C["itemPrice"].Css!).First.InnerTextAsync();
    var unit = PriceParser.Parse(priceText, c.Product.Currency);                               // Scraping.Core — "R$ 1.234,56" / "US $12.34"
    var shot = await evidence.ScreenshotAsync(page, id, OrderSteps.CartVerified, c.Ct);

    if (qty != c.Item.Qty) throw new SelectorPurchaseException(OrderSteps.CartVerified, $"qty no carrinho {qty} ≠ {c.Item.Qty}");

    var check = PriceToleranceChecker.Check(c.Item.UnitPriceOrig, unit, opt.Value.PriceTolerancePct);
    await tx.AppendEventAsync(id, OrderSteps.CartVerified, $"Carrinho: {qty} × {unit:F2} {c.Product.Currency} (Δ {check.DeltaPct:F2}%)", shot,
                              new { check.Expected, check.Actual, check.DeltaPct, tolerance = opt.Value.PriceTolerancePct }, check.WithinTolerance ? EventLevel.Ok : EventLevel.Warn, c.Ct);
    if (!check.WithinTolerance) throw new PriceMismatchException(check.Expected, check.Actual, check.DeltaPct);
    return new CartResult(unit, qty, unit * qty, shot);
}
```

**Idempotência de carrinho** (retry do consumer, 05-02): antes de abrir o produto, `AddToCartAsync` chama `cartVerifier.TryFindExistingAsync(c)`; se o item já está no carrinho com a quantidade correta, pula direto para a verificação; se está com quantidade diferente, remove a linha (`itemRemove`) e segue o fluxo normal. Registrar evento `warn` "Carrinho continha item de tentativa anterior".

### 8. `ClearCartAsync`

Abre o carrinho, localiza a linha do produto (mesmo filtro), clica `itemRemove`, confirma diálogo (`GetByRole(Button, "Confirmar|OK|Remover")`), evento `Cancelled "Item removido do carrinho"`. Best-effort: falhas viram evento `warn`, nunca exceção para o chamador.

## Critérios de aceite

- **Given** produto com variação `{"Cor":"Preto"}` e `selector_hint` CSS válido, **When** `AddToCartAsync`, **Then** eventos `ProductOpened, VariantSelected, QtySet, AddedToCart, CartVerified` com screenshot em cada um, e `CartResult.Qty == requested_qty`.
- **Given** `selector_hint` CSS obsoleto, **When** seleção, **Then** fallback por texto seleciona a opção correta (classe `selected`).
- **Given** opção inexistente no DOM, **When** seleção, **Then** `SelectorPurchaseException("opção 'X' de 'Cor'")` → `Failed` + DLQ.
- **Given** preço esperado 10,00 e carrinho 10,40, **When** verifica, **Then** Δ 4% → `CartResult`; evento `ok`.
- **Given** preço esperado 10,00 e carrinho 10,60, **When** verifica, **Then** Δ 6% → `PriceMismatchException` → `PriceChanged` com payload `{Expected, Actual, Pct}`.
- **Given** pop-up de cupom cobrindo o botão, **When** fluxo roda, **Then** pop-up é fechado e o clique em "Adicionar ao carrinho" ocorre sem `intercepts pointer events`.
- **Given** carrinho já contém o item de tentativa anterior com qty correta, **When** retry, **Then** não adiciona de novo; vai direto à verificação.
- **Given** "Enviar de: Brasil" disponível, **When** seleção, **Then** opção Brasil selecionada; preço comparado após a seleção.

## Testes

- `PriceToleranceCheckerTests` (Core, `Category=Purchase`): limites (exatamente 5% → dentro; 5,0001% → fora), simetria, `expected<=0` lança, arredondamento.
- `AliExpressFlowTests` (Playwright + fixtures `aliexpress-product.html`, `aliexpress-product-coupon-popup.html`, `aliexpress-cart.html` com JS mínimo que marca `selected`, atualiza preço por variação e persiste carrinho em `localStorage`; servidas por Kestrel de teste — 05-08): todos os cenários acima.
- `VariantSelectorTests`: hint CSS, hint props, fallback, opção desabilitada → `VariantUnavailableException`.
- `PopupDismisserTests`: 3 overlays empilhados; nenhum overlay (não trava, ≤ 1 s).

## Definition of Done

- [ ] `AliExpressPurchaseFlow` registrado como keyed `IPurchaseFlow`.
- [ ] Seções `popups`, `product`, `cart` em `selectors.aliexpress.json`; nenhum XPath absoluto; nenhum seletor em C#.
- [ ] `PriceToleranceChecker` em Core com testes de borda.
- [ ] `VariantUnavailableException` mapeada para `PriceChanged(reason=unavailable)` no orquestrador.
- [ ] Idempotência de carrinho em retry.
- [ ] `ClearCartAsync` best-effort.
- [ ] Fixtures HTML + testes Playwright verdes em CI (imagem `mcr.microsoft.com/playwright/dotnet`).
- [ ] Runbook curto `docs/runbooks/aliexpress-seletores.md` explicando como gravar trace e atualizar o JSON.

## Riscos e observações

- **DOM por país/AB-test**: o AliExpress serve variantes de layout; manter 2 conjuntos de seletores (`product` e `product_alt`) e tentar o segundo se o primeiro não achar `skuGroup` em 5 s.
- **Preço exibido com desconto de cupom/novo usuário**: o preço do carrinho pode ser menor que o `unit_price_orig` do scraper; a comparação simétrica leva a `PriceChanged` e o humano reaprova — aceitável na v1. Na v2, ler o preço "sem cupom" via `runParams`.
- **Limite de quantidade por pedido**: o site pode reduzir a quantidade digitada; tratado como `SelectorPurchaseException` para investigação (poderia ser `PriceChanged` com reason `qty_capped` — decidir com o usuário após primeiros casos reais).
- **Slider CAPTCHA no add-to-cart**: reutilizar `CaptchaGate` (05-03) se `BlockDetector` sinalizar `Captcha` após o clique.
- **Moeda**: garantir que o scraper e o bot veem a mesma moeda (cookie `aep_usuc_f` com `c_tp=BRL` ou `USD`, consistente com `supplier_product.currency`); se o carrinho mostrar outra moeda, lançar `SelectorPurchaseException("moeda divergente")`.

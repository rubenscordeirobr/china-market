# 01-04 — Scraper AliExpress: cookie de país/moeda, JSON embutido, "ships from", SKUs e slider CAPTCHA

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | playwright-scraper |
| Depende de | 00-03 (entidades), 00-07 (`ChinaMarketMetrics.CaptchasSolved`), 01-01 (`PageVisit`, `SelectorRegistry`, `BlockDetector`, breaker), 01-02 (`ISessionManager` com proxy residencial BR), 01-03 (`SupplierProductDto`, `SupplierUpsertService`, `RakumartParser` helpers culturais) |
| Estimativa | 5d |
| Status | done |

## Objetivo

Implementar `IAliExpressScraper : IScraper<SupplierProductDto>` em `ChinaMarket.Worker.Supplier/Scrapers/AliExpress/` com: fixação do cookie `aep_usuc_f` (país BR, moeda BRL, idioma pt) antes da primeira navegação; busca por keyword com extração de dados do **JSON embutido** (`window._dida_config_`/`runParams`/`__AER_DATA__` — a chave exata é hipótese a validar) em vez do DOM; página de produto com seleção de "Enviar de" (China vs Brasil), variações SKU (`skuId`, `propertyValueIds`, preço, estoque), vendedor (loja, avaliação, seguidores), vendidos, frete estimado e prazo; detecção do **slider CAPTCHA** (`baxia`/`punish`) com solver via API (`ICaptchaSolver`) e fallback para fila humana; fixtures e testes offline. Persistência reaproveita `SupplierUpsertService` (01-03).

## Contexto (trechos da arquitetura relevantes)

- §5.2 AliExpress: "Alta (slider CAPTCHA, geolocalização de preço) — Fixar `aep_usuc_f` (país/moeda BRL) no cookie, proxy residencial, interceptar JSON embutido `window._d_c_.DCData` / `runParams`; solver para slider".
- §4.4 AliExpress: "Atenção a pop-ups de cupom, seleção de 'enviar de: China' vs 'Brasil', e à aba de variações que muda DOM por país. Usar seletores por `data-*`/texto e `getByRole`, nunca XPath absoluto."
- §5.1 L5: "Solver de CAPTCHA via API"; "Fila humana: screenshot + VNC no dashboard". §1 Ext: "Solver de CAPTCHA — 2Captcha / CapSolver".
- §2.3: "frete_unit_brl = … AliExpress: por item"; "imposto = (custo + frete) × 0.60 (Remessa Conforme > US$50)" — o frete por item e o "enviar de Brasil" (estoque local, sem imposto de importação) mudam a margem: gravar em `attributes.shipsFrom`.
- §2.1/§2.2: mesmas colunas de 01-03; `product_variant.selector_hint` usado pela fase 05 para clicar a variação certa.
- §5.3 métricas: `captcha_rate`; 00-07: `ChinaMarketMetrics.CaptchasSolved` (tags `platform`, `solver=api|human`).
- Agente `playwright-scraper`: "AliExpress com cookie de país/moeda BRL fixado"; "Prefira interceptar JSON".

## Escopo — dentro / fora

**Dentro**
- `Scrapers/AliExpress/{IAliExpressScraper,AliExpressScraper,AliExpressParser,AliExpressLocale,AliExpressOptions}.cs`.
- `Selectors/aliexpress.selectors.json`.
- `AntiBot/Captcha/{ICaptchaSolver,CaptchaChallenge,CaptchaResult,NoopCaptchaSolver,HumanQueueCaptchaSolver}` em `Scraping.Core` + `SliderCaptchaHandler` (AliExpress).
- Tabela `captcha_request` (fila humana) + publicação de evento Redis `captcha:requested` (a UI que resolve é fase 05/06; aqui o worker **espera** até timeout).
- Fixtures de busca/produto (JSON embutido + HTML) e testes.

**Fora**
- Implementação concreta do solver pago (`CapSolverClient`) — fase 06 (aqui a interface + `Noop` que retorna `Unsolved`). Login na conta AliExpress e compra (fase 05). Cupons/preço com cupom (gravar preço sem cupom; `attributes.coupon` opcional).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Reconhecimento — dia 1 (obrigatório)

Tudo abaixo sobre a estrutura da página é **hipótese**: o AliExpress muda o nome do objeto global com frequência (`runParams` → `_d_c_` → `__AER_DATA__`/`_dida_config_`) e o DOM varia por país/experimento. Procedimento:

1. Com proxy residencial BR e cookie fixado, abrir `https://pt.aliexpress.com/w/wholesale-fone-tws.html` e `https://pt.aliexpress.com/item/{id}.html` em `SelectorProbe --headed --record`.
2. No console: `Object.keys(window).filter(k => /run|dida|AER|_d_c_|__INIT/i.test(k))` → anotar qual objeto contém `data.root.fields` (produto) e `mods.itemList.content` (busca). Salvar `JSON.stringify(window[chave])` como fixture.
3. Na busca, confirmar se a listagem também vem em XHR (`/fn/search-pc/index` com JSON `mods.itemList.content[]`) — se vier, interceptar **essa** resposta é mais estável que o objeto global.
4. Na página de produto: confirmar seletor do seletor "Enviar de" (`data-sku-col`, `div[class*='sku-item']`, texto "Enviar de"), e que trocar para "Brasil" dispara nova chamada `mtop.aliexpress.pdp.pc.query` — interceptar para obter preço/estoque do "ships from" sem reparsear DOM.
5. Provocar o slider: abrir 15 páginas seguidas sem delay → capturar HTML/URL do desafio (`punish?x5secdata=…`, iframe `baxia-dialog`, `#nc_1_n1z`) para a fixture `captcha_slider.html` e para os marcadores do `BlockDetector`.
6. Atualizar `aliexpress.selectors.json` (`version`) e `docs/sites/aliexpress.md` com prints e nomes de objetos.

### 2. Locale fixado — `AliExpressLocale.cs`

```csharp
public static class AliExpressLocale
{
    /// <summary>Cookie que fixa país de envio, moeda, idioma e região de preço. Sem ele o preço vem em USD/CNY conforme IP.</summary>
    public static Cookie[] Cookies(DateTimeOffset now) =>
    [
        new() { Name = "aep_usuc_f", Value = "site=bra&c_tp=BRL&region=BR&b_locale=pt_BR&ups_d=1|1|1|1&ups_u_t=" + now.ToUnixTimeMilliseconds(),
                Domain = ".aliexpress.com", Path = "/", Expires = now.AddDays(30).ToUnixTimeSeconds(), Secure = true, SameSite = SameSiteAttribute.None },
        new() { Name = "intl_locale", Value = "pt_BR", Domain = ".aliexpress.com", Path = "/", Expires = now.AddDays(30).ToUnixTimeSeconds() },
        new() { Name = "xman_us_f", Value = "x_locale=pt_BR&x_l=0&x_c_chg=1&acs_rt=", Domain = ".aliexpress.com", Path = "/", Expires = now.AddDays(30).ToUnixTimeSeconds() },
    ];

    public static async Task EnsureAsync(IBrowserContext ctx, CancellationToken ct)
    {
        var existing = await ctx.CookiesAsync(["https://pt.aliexpress.com"]);
        if (existing.Any(c => c.Name == "aep_usuc_f" && c.Value.Contains("c_tp=BRL") && c.Value.Contains("region=BR"))) return;
        await ctx.AddCookiesAsync(Cookies(DateTimeOffset.UtcNow));
    }
}
```
Valor do cookie é **hipótese baseada no formato conhecido** (`site=bra&c_tp=BRL&region=BR&b_locale=pt_BR`); validar no dia 1 lendo o cookie que o próprio site grava ao escolher "Brasil / BRL / Português" no seletor do rodapé. Verificação em runtime: após a primeira página, `parser.DetectCurrency(json)` deve retornar `BRL`; se não, lançar `LocaleMismatchException` (o run falha cedo, sem poluir preços).

### 3. `Selectors/aliexpress.selectors.json` (hipótese inicial)

```json
{
  "site": "aliexpress", "version": "2026-08-20.1", "baseUrl": "https://pt.aliexpress.com",
  "pages": {
    "search": {
      "url": "/w/wholesale-{keywordSlug}.html?page={page}&g=y&SortType=total_tranpro_desc",
      "selectors": {
        "resultCard": { "css": "[data-product-id], div[class*='search-item-card'], a[class*='search-card-item']", "required": true, "note": "HIPÓTESE; usado só como sanidade — dados vêm do JSON" },
        "nextPage":   { "role": "link", "name": "Próximo", "required": false },
        "cookieOk":   { "role": "button", "name": "Aceitar", "required": false },
        "closeCouponPopup": { "css": "[class*='pop-close'], button[aria-label='Fechar']", "required": false }
      },
      "intercept": { "urlGlob": "**/fn/search-pc/index*", "required": false, "jsonPath": "$.mods.itemList.content", "note": "HIPÓTESE" },
      "embedded": { "globals": ["_dida_config_._init_data_.data.data.root.fields.mods.itemList.content", "runParams.mods.itemList.content", "__AER_DATA__"], "note": "HIPÓTESE — ordem de tentativa" }
    },
    "product": {
      "url": "/item/{externalId}.html",
      "selectors": {
        "title":        { "css": "h1[data-pl='product-title'], h1", "required": true },
        "price":        { "css": "[class*='price--currentPriceText'], .product-price-value", "required": false, "note": "fallback; preferir JSON" },
        "shipsFromGroup": { "text": "Enviar de", "required": false, "note": "grupo de SKU 'Enviar de' (China/Brasil)" },
        "skuItem":      { "css": "[data-sku-col], div[class*='sku-item--'] ", "required": false },
        "skuSelected":  { "css": "[class*='sku-item--selected']", "required": false },
        "soldCount":    { "text": "vendido", "required": false },
        "storeName":    { "css": "[data-pl='store-name'], a[class*='store-header--storeName']", "required": false },
        "storeLink":    { "css": "a[href*='/store/']", "attr": "href", "required": false },
        "storeRating":  { "css": "[class*='store-header--rating'], [data-pl='store-rating']", "required": false },
        "shipping":     { "text": "Frete", "required": false },
        "captchaFrame": { "css": "iframe[src*='punish'], #baxia-dialog, .baxia-dialog-content, #nc_1_n1z", "required": false },
        "captchaSlider":{ "css": "#nc_1_n1z, .nc_iconfont.btn_slide, span[class*='slider']", "required": false }
      },
      "intercept": { "urlGlob": "**/mtop.aliexpress.pdp.pc.query*", "required": false, "jsonPath": "$.data.result", "note": "HIPÓTESE: chamada ao trocar SKU/ships-from" },
      "embedded": { "globals": ["_d_c_.DCData", "runParams.data", "__AER_DATA__", "_dida_config_._init_data_.data.data.root.fields"], "note": "HIPÓTESE — 1ª que existir" }
    }
  }
}
```
`embedded.globals` é uma extensão do schema (01-01): lista de caminhos JS tentados em ordem por `EmbeddedJsonExtractor`.

### 4. Extração de JSON embutido — `Scrapers/AliExpress/EmbeddedJsonExtractor.cs`

```csharp
public static class EmbeddedJsonExtractor
{
    /// <summary>Tenta cada caminho global (ex.: "runParams.data"); devolve o primeiro JSON não nulo e o caminho usado.</summary>
    public static async Task<(string Json, string Path)?> TryAsync(IPage page, IReadOnlyList<string> globals)
    {
        foreach (var path in globals)
        {
            var js = $$"""
                () => { try { const v = {{path}}.split('.').reduce((o,k) => o == null ? undefined : o[k], window);
                        return v == null ? null : JSON.stringify(v); } catch { return null; } }
                """.Replace("{{path}}", $"'{path}'");
            var json = await page.EvaluateAsync<string?>(js);
            if (!string.IsNullOrEmpty(json) && json.Length > 200) return (json, path);
        }
        // Fallback: <script> inline contendo o nome do objeto (SSR) — regex só para achar o bloco, parse com System.Text.Json
        var html = await page.ContentAsync();
        var m = Regex.Match(html, @"window\.(runParams|_d_c_|__AER_DATA__|_dida_config_)\s*=\s*(\{.*?\});?\s*</script>", RegexOptions.Singleline);
        return m.Success ? (m.Groups[2].Value, m.Groups[1].Value) : null;
    }
}
```

### 5. Scraper — `AliExpressScraper.cs` (trechos que diferem do Rakumart)

```csharp
public sealed class AliExpressScraper(SelectorRegistry selectors, PageVisit visit, ScrapeResiliencePipelines pipelines, AliExpressParser parser,
    SliderCaptchaHandler captcha, IOptions<AliExpressOptions> opt, ChinaMarketMetrics metrics, ILogger<AliExpressScraper> log) : IAliExpressScraper
{
    public PlatformCode Platform => PlatformCode.AliExpress;
    private SelectorSet S => selectors.Get("aliexpress");

    public async IAsyncEnumerable<SupplierProductDto> ScrapeAsync(ScrapeContext ctx, [EnumeratorCancellation] CancellationToken ct)
    {
        await AliExpressLocale.EnsureAsync(ctx.Browser, ct);              // ANTES de qualquer navegação
        var page = await ctx.Browser.NewPageAsync();
        await page.RouteAsync("**/*.{png,jpg,jpeg,webp,gif,woff,woff2,mp4}", r => r.AbortAsync());   // economiza banda de proxy residencial (§5.3 custo por GB)
        var host = new Uri(S.BaseUrl).Host;

        foreach (var keyword in ctx.Keywords)
        {
            for (var p = 1; p <= ctx.Limits.MaxPagesPerKeyword; p++)
            {
                var cards = await pipelines.For(host).ExecuteAsync(async k => await LoadSearchAsync(page, keyword, p, k), ct);
                if (cards.Count == 0) break;
                foreach (var card in cards.Where(c => seen.Add(c.ExternalId)))
                {
                    SupplierProductDto? dto = null;
                    try { dto = await pipelines.For(host).ExecuteAsync(async k => await ScrapeProductAsync(page, card, k), ct); await ctx.Progress.ItemFoundAsync(ct); }
                    catch (BlockedException ex) when (ex.Signal == BlockSignal.Captcha)
                    {
                        var solved = await captcha.TryResolveAsync(page, ctx, ct);     // API → humano → desiste
                        if (!solved) { await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, ct); throw; }
                        continue;   // item será re-tentado no próximo run; não insistimos na mesma sessão
                    }
                    catch (BlockedException ex) { await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, ct); throw; }
                    catch (ParseException ex) { await ctx.Progress.ItemFailedAsync(ex.Message, ct); }
                    if (dto is not null) yield return dto;
                }
            }
        }
    }

    private async Task<IReadOnlyList<ListingCard>> LoadSearchAsync(IPage page, string keyword, int pageNo, CancellationToken ct)
    {
        var slug = keyword.Trim().ToLowerInvariant().Replace(' ', '-');
        var url = S.BaseUrl + S.Pages["search"].Url.Replace("{keywordSlug}", slug).Replace("{page}", pageNo.ToString());
        var xhr = page.WaitForResponseAsync(r => r.Url.Contains("/fn/search-pc/index") && r.Ok, new() { Timeout = 12_000 });
        await visit.GotoAsync(page, url, new("AliExpress", "search"), ct);
        await TryClickAsync(page, S.Get("search", "closeCouponPopup"));       // §4.4 pop-ups de cupom
        await HumanBehavior.ScrollLikeHumanAsync(page, ct, steps: 5);         // itemList carrega por scroll

        string json; string source;
        try { json = await (await xhr).TextAsync(); source = "xhr"; }
        catch (TimeoutException)
        {
            var emb = await EmbeddedJsonExtractor.TryAsync(page, S.Pages["search"].Embedded!.Globals)
                      ?? throw new ParseException("aliexpress", "search", "sem XHR nem JSON embutido — mudou o nome do objeto?", (await page.ContentAsync())[..2000]);
            (json, source) = emb;
        }
        var cards = parser.ParseSearch(json, source);
        if (parser.DetectCurrency(json) is { } cur && cur != "BRL") throw new LocaleMismatchException(cur);
        return cards;
    }

    private async Task<SupplierProductDto> ScrapeProductAsync(IPage page, ListingCard card, CancellationToken ct)
    {
        await visit.GotoAsync(page, card.Url, new("AliExpress", "product"), ct);
        var emb = await EmbeddedJsonExtractor.TryAsync(page, S.Pages["product"].Embedded!.Globals)
                  ?? throw new ParseException("aliexpress", "product", "JSON embutido ausente", (await page.ContentAsync())[..2000]);
        var dto = parser.ParseProduct(emb.Json, card.Url, DateTimeOffset.UtcNow);

        // "Enviar de": preferência configurável (China = preço base; Brasil = sem imposto de importação). Se a opção preferida existir e não for a selecionada, clica e intercepta o recálculo.
        if (opt.Value.PreferredShipsFrom is { } pref && dto.ShipsFromOptions.Contains(pref) && dto.ShipsFrom != pref)
        {
            var recalc = page.WaitForResponseAsync(r => r.Url.Contains("mtop.aliexpress.pdp.pc.query") && r.Ok, new() { Timeout = 10_000 });
            await page.GetByText(pref, new() { Exact = true }).First.ClickAsync();
            await HumanDelay.RandomAsync(800, 2000, ct);
            try { dto = parser.ApplyShipsFromUpdate(dto, await (await recalc).TextAsync(), pref); }
            catch (TimeoutException) { log.LogDebug("Sem recálculo XHR para ships-from; mantendo {From}", dto.ShipsFrom); }
        }
        return dto;
    }
}
```
`AliExpressOptions`: `PreferredShipsFrom = "China"`, `MaxSkuPerProduct = 60`, `CaptchaHumanTimeout = 00:04:00`.

### 6. Parser — `AliExpressParser.cs` (JSON, testável offline)

Caminhos esperados no JSON de produto (hipótese; confirmar no dia 1, campos marcados `?` podem variar):

| Campo DTO | Caminho JSON (hipótese) |
|---|---|
| `Title` | `productInfoComponent.subject` ou `titleModule.subject` |
| `Price` | `priceComponent.discountPrice.minActivityAmount.value` → senão `priceModule.minAmount.value` |
| moeda | `...minAmount.currency` (deve ser `BRL`) |
| `Variants` | `skuComponent.productSKUPropertyList[]` (nomes/valores) × `priceComponent.skuPriceList[]` (`skuId`, `skuPropIds`, `skuVal.skuAmount.value`, `skuVal.availQuantity`) |
| `ShipsFrom` | propriedade cujo `skuPropertyName` ∈ {"Enviar de", "Ships From"}; `skuPropertyValues[].propertyValueName` |
| `Seller` | `sellerComponent.storeNum` (externalId), `storeName`, `storeComponent.evarageStar`/`positiveRate`, `followers` |
| `SoldCount` | `tradeComponent.formatTradeCount` ("1.234 vendidos") |
| frete | `shippingModule`/`webGeneralFreightCalculateComponent.originalLayoutResultList[0].bizData.displayAmount` + `deliveryDayMax` |
| imagens | `imageComponent.imagePathList[]` |

```csharp
public sealed class AliExpressParser
{
    public IReadOnlyList<ListingCard> ParseSearch(string json, string source) { /* content[] → productId, title.displayTitle, prices.salePrice.minPrice, image.imgUrl, trade.tradeDesc */ }
    public string? DetectCurrency(string json) { /* primeiro "currency":"XXX" ou "currencyCode" */ }

    public SupplierProductDto ParseProduct(string json, string url, DateTimeOffset now)
    {
        var root = JsonNode.Parse(json)!;
        var title = First(root, "productInfoComponent.subject", "titleModule.subject") ?? throw new ParseException("aliexpress", "product", "sem título");
        var (price, currency) = ParsePrice(root);
        if (currency != "BRL") throw new LocaleMismatchException(currency);

        var props = ParseSkuProperties(root);            // [{propId, name:"Cor", values:[{valueId, name:"Preto", image?}]}]
        var skus = ParseSkuPrices(root);                 // [{skuId, propIds:"14:193;200007763:201336100", amount, stock}]
        var shipsFromProp = props.FirstOrDefault(p => p.Name is "Enviar de" or "Ships From");
        var variants = skus.Select(s =>
        {
            var options = s.PropIds.Split(';').Select(pair => pair.Split(':')).ToDictionary(
                kv => props.First(p => p.PropId == kv[0]).Name, kv => props.First(p => p.PropId == kv[0]).Values.First(v => v.ValueId == kv[1]).Name);
            return new VariantDto(s.SkuId, options, s.Amount, s.Stock, string.Join(';', options.Select(o => $"{o.Key}={o.Value}")), null);
        }).Where(v => shipsFromProp is null || v.Options.GetValueOrDefault(shipsFromProp.Name) == DefaultShipsFrom(root)).ToList();

        return new SupplierProductDto(PlatformCode.AliExpress, ExtractItemId(url), url, title, Currency.BRL, price, [new(1, price)],
            Moq: 1, WeightKg: ParseWeight(root), ImageUrl: Images(root).FirstOrDefault(), Images: Images(root), Variants: variants, Seller: ParseSeller(root),
            SoldCount: ParseSold(root), ShippingEstimateBrl: ParseShipping(root, out var days), InStock: skus.Any(s => s.Stock > 0),
            Attributes: new JsonObject { ["shipsFrom"] = DefaultShipsFrom(root), ["shipsFromOptions"] = new JsonArray(shipsFromProp?.Values.Select(v => (JsonNode)v.Name).ToArray() ?? []),
                                        ["deliveryDaysMax"] = days, ["source"] = "embedded" }, now)
        { ShipsFrom = DefaultShipsFrom(root), ShipsFromOptions = shipsFromProp?.Values.Select(v => v.Name).ToArray() ?? [] };
    }
    public SupplierProductDto ApplyShipsFromUpdate(SupplierProductDto dto, string mtopJson, string shipsFrom) { /* substitui price/variants/shipping pelo resultado do recálculo */ }
}
```
`SupplierProductDto` ganha propriedades `init` opcionais `ShipsFrom`/`ShipsFromOptions` (01-03 — adicionar com default `null`/vazio). Helpers monetários reutilizam `RakumartParser.ParseMoney` (mover para `Scraping.Core/Parsing/MoneyParser.cs` no refactor).

### 7. Slider CAPTCHA — `AntiBot/Captcha/` (Core) + `SliderCaptchaHandler` (AliExpress)

```csharp
public sealed record CaptchaChallenge(Guid Id, PlatformCode Platform, string Kind, string PageUrl, string ScreenshotPath, Guid SessionId, long ScrapeRunId);
public sealed record CaptchaResult(bool Solved, string Solver, string? Token = null, string? Error = null);

public interface ICaptchaSolver
{
    string Name { get; }                                                // "capsolver" | "2captcha" | "human" | "noop"
    Task<CaptchaResult> SolveAsync(CaptchaChallenge c, IPage page, CancellationToken ct);
}

/// <summary>Fase 01: sem provedor. Retorna Unsolved para o handler cair na fila humana.</summary>
public sealed class NoopCaptchaSolver : ICaptchaSolver { public string Name => "noop"; public Task<CaptchaResult> SolveAsync(CaptchaChallenge c, IPage p, CancellationToken ct) => Task.FromResult(new CaptchaResult(false, Name, Error: "sem solver configurado")); }

/// <summary>Grava captcha_request, publica 'captcha:requested' no Redis e aguarda alguém marcar como resolvido (ou timeout).</summary>
public sealed class HumanQueueCaptchaSolver(IDbContextFactory<AppDbContext> factory, IProgressPublisher pub, IConnectionMultiplexer redis, IOptions<CaptchaOptions> opt) : ICaptchaSolver
{
    public string Name => "human";
    public async Task<CaptchaResult> SolveAsync(CaptchaChallenge c, IPage page, CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
        { db.CaptchaRequests.Add(new CaptchaRequest { Id = c.Id, Platform = c.Platform, Kind = c.Kind, PageUrl = c.PageUrl, ScreenshotPath = c.ScreenshotPath, Status = CaptchaStatus.Pending, CreatedAt = DateTimeOffset.UtcNow }); await db.SaveChangesAsync(ct); }
        await pub.PublishAsync("captcha:requested", c, ct);
        // Espera: a fase 05/06 entrega a UI (noVNC/headed remoto). Aqui, polling do status; o humano resolve no browser headed em dev.
        var until = DateTimeOffset.UtcNow.Add(opt.Value.HumanTimeout);
        while (DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(3000, ct);
            if (!await page.Locator("#nc_1_n1z, #baxia-dialog, iframe[src*='punish']").First.IsVisibleAsync()) return new(true, Name);   // desafio sumiu = resolvido
        }
        await using var db2 = await factory.CreateDbContextAsync(ct);
        await db2.CaptchaRequests.Where(x => x.Id == c.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, CaptchaStatus.Expired), ct);
        return new(false, Name, Error: "timeout humano");
    }
}

public sealed class SliderCaptchaHandler(IEnumerable<ICaptchaSolver> solvers, ChinaMarketMetrics metrics, IOptions<BrowserOptions> bo, ILogger<SliderCaptchaHandler> log)
{
    /// <summary>Ordem: solvers de API (se houver) → humano. Retorna true se a página voltou ao normal.</summary>
    public async Task<bool> TryResolveAsync(IPage page, ScrapeContext ctx, CancellationToken ct)
    {
        var shot = Path.Combine(bo.Value.TraceDir, ctx.ScrapeRunId.ToString(), $"captcha-{DateTimeOffset.UtcNow:HHmmss}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(shot)!); await page.ScreenshotAsync(new() { Path = shot, FullPage = false });
        var challenge = new CaptchaChallenge(Guid.NewGuid(), PlatformCode.AliExpress, "slider", page.Url, shot, Guid.Empty, ctx.ScrapeRunId);
        foreach (var solver in solvers.OrderBy(s => s.Name == "human" ? 1 : 0))
        {
            var r = await solver.SolveAsync(challenge, page, ct);
            metrics.CaptchasSolved.Add(r.Solved ? 1 : 0, new("platform", "AliExpress"), new("solver", solver.Name));
            if (r.Solved) { await HumanDelay.RandomAsync(2000, 4000, ct); return true; }
            log.LogWarning("Solver {Solver} falhou: {Err}", solver.Name, r.Error);
        }
        return false;
    }
}
```
Entidade nova `CaptchaRequest` (`captcha_request`: `id uuid, platform, kind, page_url, screenshot_path, status Pending|Solved|Expired, created_at, resolved_at, resolved_by uuid?`) — migration `AddCaptchaRequest` (agente `dotnet-core-data`). Solver automático de slider (arrastar com trajetória humana: `page.Mouse.Down/Move` em passos com easing) fica como `SliderDragSolver` experimental na fase 06 — o AliExpress costuma detectá-lo; por isso a estratégia primária é **evitar** o desafio (proxy residencial + throttle + sessão reutilizada) e o breaker pausa o domínio quando ele aparece repetidamente.

### 8. Registro

`Program.cs` (Worker.Supplier): `AddSingleton<AliExpressParser>()`, `AddSingleton<IAliExpressScraper, AliExpressScraper>()`, `AddSingleton<SliderCaptchaHandler>()`, `AddSingleton<ICaptchaSolver, NoopCaptchaSolver>()`, `AddSingleton<ICaptchaSolver, HumanQueueCaptchaSolver>()`, `Configure<AliExpressOptions>`, `Configure<CaptchaOptions>`. `scrape_job` id 2 (00-08 seed, `enabled=false`) é habilitado via tela de Operações depois do smoke test passar.

## Critérios de aceite (Given/When/Then)

1. **Given** context novo, **When** `AliExpressLocale.EnsureAsync` e navegação para a busca, **Then** o cookie `aep_usuc_f` enviado contém `c_tp=BRL` e `region=BR`, e `DetectCurrency` do JSON retorna `BRL`.
2. **Given** JSON de busca com moeda `USD` (fixture alterada), **When** `LoadSearchAsync`, **Then** `LocaleMismatchException` antes de emitir qualquer item.
3. **Given** fixture `search_fone-tws.xhr.json`, **When** `ParseSearch`, **Then** ≥ 40 cards com `ExternalId` numérico, preço decimal e URL `/item/{id}.html`.
4. **Given** fixture `product_tws_multi-sku.embedded.json`, **When** `ParseProduct`, **Then** título, `Currency=BRL`, `Variants.Count ≥ 4` com `Options` (`Cor`) e `Sku` = `skuId`, `ShipsFromOptions` contém `China`, `Seller.ExternalId` = `storeNum`, `SoldCount` inteiro, `ShippingEstimateBrl` decimal e `attributes.deliveryDaysMax` inteiro.
5. **Given** produto com "Enviar de" = `China` selecionado e `PreferredShipsFrom=Brasil` disponível, **When** `ScrapeProductAsync` com rota interceptada servindo `mtop_shipsfrom_brasil.json`, **Then** DTO final tem `ShipsFrom=Brasil`, preço/variantes do recálculo e `attributes.shipsFrom="Brasil"`.
6. **Given** página de produto respondendo com `captcha_slider.html`, **When** `ScrapeAsync`, **Then** `BlockDetector` → `Captcha`, `SliderCaptchaHandler` é invocado, screenshot gravado, `captcha_request` criado com `Pending`, evento `captcha:requested` publicado; com `NoopCaptchaSolver` + timeout humano curto (teste) → `BlockedException` sobe e `Progress.BlockDetectedAsync` chamado.
7. **Given** o desafio some durante a espera (teste substitui a rota por HTML normal), **Then** `TryResolveAsync` retorna `true`, métrica `CaptchasSolved{solver=human}` +1 e o run continua.
8. **Given** imagens/fontes, **When** navegação, **Then** requests `.png/.jpg/.woff` abortadas (nenhuma entra no HAR do teste).
9. **Given** `SCRAPER_SMOKE=1` e proxy BR configurado, **When** smoke, **Then** busca real "fone tws" retorna cards em BRL e 1 produto parseado sem exceção.

## Testes

`tests/ChinaMarket.ScraperTests/AliExpress/` — fixtures em `Fixtures/aliexpress/` (`search_*.xhr.json`, `search_*.embedded.json`, `product_*.embedded.json`, `mtop_shipsfrom_*.json`, `captcha_slider.html`, `product_*.html` para fallback SSR):

- `AliExpressParserTests` (`Category=Parser`): cenários 3, 4, `ApplyShipsFromUpdate`, `DetectCurrency`, `[Theory]` em todas as fixtures de produto; `ParseProduct_sem_titulo_lanca_ParseException`.
- `AliExpressLocaleTests` (`Category=Browser`): cenário 1 contra rota local que ecoa o header `Cookie`.
- `AliExpressScraperTests` (`Category=Browser`, Chromium + `RouteAsync`): cenários 2, 5, 6, 7, 8.
- `HumanQueueCaptchaSolverTests` (`Category=Data`, Testcontainers Postgres + Redis): cria `captcha_request`, publica evento, expira por timeout.
- `AliExpressSmokeTests` (`Category=Smoke`): cenário 9.

## Definition of Done (checklist)

- [ ] Dia 1 documentado em `docs/sites/aliexpress.md`: nome do objeto global, endpoint XHR de busca, endpoint mtop de SKU, formato real do `aep_usuc_f`, HTML do slider
- [ ] `AliExpressLocale` com verificação de moeda em runtime (`LocaleMismatchException`)
- [ ] `aliexpress.selectors.json` com `embedded.globals` (schema 01-01 estendido) e `version` atualizada
- [ ] `EmbeddedJsonExtractor`, `AliExpressParser` (busca, produto, ships-from, vendedor, vendidos, frete), `SupplierProductDto.ShipsFrom/ShipsFromOptions`
- [ ] `ICaptchaSolver`/`NoopCaptchaSolver`/`HumanQueueCaptchaSolver`/`SliderCaptchaHandler`; entidade + migration `AddCaptchaRequest`; evento `captcha:requested`
- [ ] Bloqueio de recursos estáticos via `RouteAsync` (economia de proxy)
- [ ] ≥ 8 fixtures commitadas; testes `Parser`, `Browser`, `Data` verdes; smoke gated
- [ ] Métrica `CaptchasSolved` emitida; `captcha_rate` derivável (captchas / páginas) no Seq
- [ ] `dotnet build -warnaserror` verde; nenhum seletor em C#

## Riscos e observações

- **Nome do objeto global muda** sem aviso: por isso a lista ordenada em JSON + fallback por regex no HTML + smoke diário (fase 06). Quando quebrar, o conserto é editar `embedded.globals`, não código.
- **Preço com/sem cupom e "preço para novos usuários"**: gravar sempre o preço base (`minActivityAmount` = preço promocional vigente para todos). Registrar `attributes.coupon` se houver, sem aplicar.
- **"Enviar de Brasil"** normalmente tem preço maior e estoque menor, mas dispensa Remessa Conforme — a fase 02 deve considerar `attributes.shipsFrom` ao calcular imposto (nota para 02-06). Default `China` mantém comparabilidade com Rakumart.
- **Slider CAPTCHA frequente** = sinal de fingerprint/proxy ruim. Meta operacional: `captcha_rate < 2%`; acima disso, o problema é sessão (01-02), não o solver.
- **Custo de proxy residencial**: páginas do AliExpress pesam 3–6 MB com imagens; com o bloqueio de estáticos caem para ~400 KB. 500 produtos/run × 4 runs/dia ≈ 0,8 GB/dia — dentro da estimativa §5.3 (5–10 GB/mês) só com `MaxItemsPerRun` disciplinado.
- **ToS**: volume respeitoso, sem login, sem dados pessoais; contas de bot dedicadas quando a fase 05 exigir login (§5.4).

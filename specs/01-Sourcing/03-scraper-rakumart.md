# 01-03 — Scraper Rakumart (`rakumart.com.br`): busca, listagem, produto, variações e persistência

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | playwright-scraper |
| Depende de | 00-03 (`SupplierProduct`, `ProductVariant`, `Seller`, `PriceHistory`, `Category` seed), 00-08 (`IFxRateProvider` para `price_brl`), 01-01 (`IScraper`, `PageVisit`, `SelectorRegistry`, `BlockDetector`), 01-02 (`ISessionManager`) |
| Estimativa | 4d |
| Status | done |

## Objetivo

Implementar `IRakumartScraper : IScraper<SupplierProductDto>` em `ChinaMarket.Worker.Supplier/Scrapers/Rakumart/` cobrindo o fluxo completo: navegação orgânica (home → busca por cada keyword da categoria → paginação até `MaxPagesPerKeyword`) → página de produto (título, preço em CNY com faixas por quantidade, MOQ, variações/SKU com preço e estoque, peso, imagens, vendedor/avaliações, frete estimado) → `SupplierProductDto`; preferindo **interceptar JSON** das chamadas XHR quando o site expuser API interna; parser puro testável com fixtures; e `SupplierUpsertService` que faz upsert em `supplier_product`/`product_variant`/`seller` por `(platform_id, external_id)` e insere `price_history` a cada captura. O consumer que dispara tudo é o 01-05.

## Contexto (trechos da arquitetura relevantes)

- §0: "Coleta produtos de fornecedores chineses — Rakumart (`rakumart.com.br`) e AliExpress — nos grupos Acessórios Mobile e Eletrônicos em Alta".
- §1.1 Supplier Scraper: "Extrai catálogo, preço, MOQ, variações, frete estimado, avaliação do vendedor".
- §2.1/§2.2: colunas de `supplier_product` (`external_id, url, title_raw, title_normalized, attributes, moq, current_price_orig, currency, shipping_estimate_brl, weight_kg, image_url, status, last_scraped_at`), `product_variant` (`sku, options, price_orig, stock, selector_hint`), `seller` (`external_id, name, rating, reviews_count, sales_count`), `price_history` (`entity_type, entity_id, price, currency, price_brl, fx_rate, captured_at`).
- §2.3: "frete_unit_brl = frete_estimado / qty (Rakumart: consolidado por kg …)" → `weight_kg` é essencial.
- §4.4 Rakumart: "sistema de agente de compras — o carrinho gera uma cotação" — o preço exibido é o do fornecedor 1688/Taobao convertido; frete internacional é estimado por peso.
- §5.2 Rakumart: "Baixa agressividade. Sessão única com IP fixo, comportamento respeitoso; considerar contato comercial para API/planilha de catálogo".
- §5.1 C4: "Navegação orgânica: home → busca → produto, não URL direta sempre". §9: "interceptação de XHR/JSON em vez de DOM".
- Agente `playwright-scraper`: "`I{Site}Scraper` em `Scrapers/` + `Selectors/{site}.selectors.json`"; "Prefira interceptar JSON (`page.WaitForResponseAsync`)"; "upsert por `(platform_id, external_id)` e inserindo `price_history` a cada captura"; fixtures em `tests/ChinaMarket.ScraperTests/Fixtures/{site}/`.

## Escopo — dentro / fora

**Dentro**
- `Scrapers/Rakumart/{IRakumartScraper,RakumartScraper,RakumartParser,RakumartSelectors,RakumartOptions}.cs`, `Scrapers/Dtos/{SupplierProductDto,VariantDto,SellerDto}.cs`.
- `Selectors/rakumart.selectors.json` (em `ChinaMarket.Scraping.Core/Selectors/`, carregado pelo `SelectorRegistry`).
- `Pipeline/SupplierUpsertService.cs` (genérico para Rakumart e AliExpress) + `TitleNormalizerLite` (lowercase/sem acento — o normalizador completo é da fase 03).
- Fixtures HTML/JSON gravadas + testes offline do parser; smoke test gated.

**Fora**
- Login no Rakumart e carrinho/cotação (fase 05). Cálculo de margem/landed cost (fase 02). Embeddings (fase 03). Consumer/`scrape_run` (01-05). Importação de catálogo via planilha/API comercial (se a Rakumart oferecer, vira spec na fase 06 e este scraper passa a fallback).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Reconhecimento do site — **dia 1, obrigatório antes de codar seletores**

A estrutura do `rakumart.com.br` **não foi verificada neste planejamento**; tudo abaixo marcado como *HIPÓTESE* precisa ser confirmado. Procedimento (≈ 2 h):

1. Abrir `https://www.rakumart.com.br` em Chromium via `dotnet run --project tools/SelectorProbe -- rakumart --headed --record` (01-01): grava HAR (`page.RouteFromHARAsync` em modo `Update`) e trace em `tests/ChinaMarket.ScraperTests/Fixtures/rakumart/raw/`.
2. Buscar "fone tws"; no DevTools → Network → filtrar `Fetch/XHR`; anotar endpoints que devolvem JSON de listagem (candidatos: `/api/.../search`, `/goods/search`, `/keywordSearchProduct`). A Rakumart é um agente que espelha 1688/Taobao, então é **provável** que exista uma API interna com `goods_id`, `price`, `title`, `imgUrl`, `shopName` — se existir, a listagem inteira vem de JSON e o DOM só serve para paginação.
3. Abrir 3 produtos (1 com variações de cor/tamanho, 1 com faixa de preço por quantidade, 1 simples); anotar: onde está o id (`/product/{id}` ou `?goods_id=`), a moeda exibida (CNY? BRL convertido? ambos?), MOQ ("mínimo 2 peças"), tabela de preço por faixa, peso ("0.25 kg"), vendedor, avaliações, estimativa de frete.
4. Preencher `rakumart.selectors.json`, rodar `SelectorProbe` novamente com `--assert` (todo seletor `required` deve ter `count > 0`) e colar a saída no PR.

Se a página de produto renderiza via JS com dados em `window.__INITIAL_STATE__`/`__NUXT__`, o parser deve **preferir esse JSON** (`page.EvaluateAsync<string>("JSON.stringify(window.__NUXT__ ?? window.__INITIAL_STATE__)")`) ao DOM.

### 2. `Selectors/rakumart.selectors.json` (hipótese inicial completa)

```json
{
  "$schema": "./SelectorSchema.json",
  "site": "rakumart",
  "version": "2026-08-20.1",
  "baseUrl": "https://www.rakumart.com.br",
  "pages": {
    "home": {
      "url": "/",
      "selectors": {
        "searchInput":  { "role": "searchbox", "name": "", "required": true, "note": "HIPÓTESE: input de busca no header; fallback css input[type=search], input[placeholder*='Pesquis']" },
        "searchButton": { "role": "button", "name": "Pesquisar", "required": false, "note": "HIPÓTESE: pode ser Enter no input" },
        "cookieAccept": { "role": "button", "name": "Aceitar", "required": false }
      }
    },
    "search": {
      "url": "/search?keyword={keyword}&page={page}",
      "selectors": {
        "resultCard":  { "css": ".goods-item, .product-card, [class*='SearchGoods'] li", "required": true, "note": "HIPÓTESE" },
        "cardLink":    { "css": "a[href*='/product'], a[href*='goods_id']", "attr": "href", "required": true, "note": "HIPÓTESE" },
        "cardTitle":   { "css": ".title, .goods-title", "required": true, "note": "HIPÓTESE" },
        "cardPrice":   { "css": ".price, .goods-price", "required": true, "note": "HIPÓTESE" },
        "cardImage":   { "css": "img", "attr": "src", "required": false },
        "emptyState":  { "text": "Nenhum resultado", "required": false },
        "nextPage":    { "role": "link", "name": "Próxima", "required": false, "note": "HIPÓTESE: ou botão '>' / .el-pager .next" }
      },
      "intercept": { "urlGlob": "**/search**", "required": false, "jsonPath": "$.data.result", "note": "HIPÓTESE — preencher após dia 1" }
    },
    "product": {
      "url": "/product/{externalId}",
      "selectors": {
        "title":        { "css": "h1, .goods-title", "required": true, "note": "HIPÓTESE" },
        "priceBlock":   { "css": ".price-box, .goods-price-box", "required": true, "note": "HIPÓTESE: contém faixas por quantidade" },
        "priceTier":    { "css": ".price-box .price-item, .step-price li", "required": false, "note": "cada item: qty 'a partir de N' + preço" },
        "moq":          { "text": "Mínimo", "required": false, "note": "HIPÓTESE: texto 'Pedido mínimo: 2 peças'" },
        "skuGroup":     { "css": ".sku-group, .goods-sku .sku-item", "required": false, "note": "grupo de variação (Cor, Tamanho)" },
        "skuGroupName": { "css": ".sku-name, .label", "required": false },
        "skuOption":    { "css": ".sku-value, .option", "required": false },
        "skuTable":     { "css": ".sku-table tr, .sku-list .item", "required": false, "note": "linha com opções + preço + estoque" },
        "weight":       { "text": "Peso", "required": false, "note": "HIPÓTESE: 'Peso: 0,25 kg' ou na ficha técnica" },
        "images":       { "css": ".goods-gallery img, .swiper-slide img", "attr": "src", "required": true },
        "sellerName":   { "css": ".shop-name, .seller-name", "required": false },
        "sellerLink":   { "css": "a[href*='/shop'], a[href*='/store']", "attr": "href", "required": false },
        "sellerRating": { "css": ".shop-rating, .seller-score", "required": false },
        "soldCount":    { "text": "vendidos", "required": false },
        "shippingEst":  { "text": "Frete estimado", "required": false, "note": "HIPÓTESE: bloco de estimativa internacional por kg" },
        "outOfStock":   { "text": "Esgotado", "required": false }
      },
      "intercept": { "urlGlob": "**/goods/detail**", "required": false, "jsonPath": "$.data", "note": "HIPÓTESE — preferir JSON se existir" }
    }
  }
}
```

### 3. DTOs — `Scrapers/Dtos/`

```csharp
public sealed record SupplierProductDto(
    PlatformCode Platform, string ExternalId, string Url, string Title, Currency Currency,
    decimal Price,                                   // menor preço da faixa de MOQ (preço "de entrada")
    IReadOnlyList<PriceTierDto> PriceTiers,          // [(minQty 2, 12.50), (minQty 50, 11.80)]
    int Moq, decimal? WeightKg, string? ImageUrl, IReadOnlyList<string> Images,
    IReadOnlyList<VariantDto> Variants, SellerDto? Seller, int? SoldCount,
    decimal? ShippingEstimateBrl, bool InStock, JsonObject Attributes, DateTimeOffset CapturedAt);

public sealed record PriceTierDto(int MinQty, decimal Price);
public sealed record VariantDto(string Sku, IReadOnlyDictionary<string, string> Options, decimal? Price, int? Stock, string? SelectorHint, string? ImageUrl);
public sealed record SellerDto(string ExternalId, string? Name, decimal? Rating, int? ReviewsCount, int? SalesCount);
```
`SelectorHint` guarda um texto estável para a fase 05 reencontrar a variação (ex.: `"Cor=Preto;Tamanho=M"`), **não** um CSS.

### 4. Scraper — `Scrapers/Rakumart/RakumartScraper.cs`

```csharp
public interface IRakumartScraper : IScraper<SupplierProductDto>;

public sealed class RakumartScraper(SelectorRegistry selectors, PageVisit visit, ScrapeResiliencePipelines pipelines,
    RakumartParser parser, IOptions<RakumartOptions> opt, ChinaMarketMetrics metrics, ILogger<RakumartScraper> log) : IRakumartScraper
{
    public PlatformCode Platform => PlatformCode.Rakumart;
    private SelectorSet S => selectors.Get("rakumart");

    public async IAsyncEnumerable<SupplierProductDto> ScrapeAsync(ScrapeContext ctx, [EnumeratorCancellation] CancellationToken ct)
    {
        var page = await ctx.Browser.NewPageAsync();
        var host = new Uri(S.BaseUrl).Host;
        var seen = new HashSet<string>(); var emitted = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(ctx.Limits.EffectiveMaxDuration);
        var t = deadline.Token;

        // navegação orgânica: home uma vez por run (§5.1 C4)
        await pipelines.For(host).ExecuteAsync(async k => await visit.GotoAsync(page, S.BaseUrl, new("Rakumart", "home"), k), t);
        await TryClickAsync(page, S.Get("home", "cookieAccept"));

        foreach (var keyword in ctx.Keywords)
        {
            for (var p = 1; p <= ctx.Limits.MaxPagesPerKeyword; p++)
            {
                var listing = await LoadSearchPageAsync(page, keyword, p, t);     // tenta JSON interceptado, cai para DOM
                if (listing.Count == 0) break;
                foreach (var card in listing)
                {
                    if (!seen.Add(card.ExternalId)) continue;
                    if (emitted >= ctx.Limits.MaxItemsPerRun) yield break;
                    SupplierProductDto? dto = null;
                    try
                    {
                        dto = await pipelines.For(host).ExecuteAsync(async k => await ScrapeProductAsync(page, card, ctx, k), t);
                        await ctx.Progress.ItemFoundAsync(t); emitted++;
                        metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "success"));
                    }
                    catch (BlockedException ex) { await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, t); throw; }   // sobe: run vira Blocked (01-05)
                    catch (ParseException ex)
                    {
                        await ctx.Progress.ItemFailedAsync(ex.Message, t); metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "failed"));
                        await SaveFailureArtifactsAsync(page, ctx.ScrapeRunId, card.ExternalId, ex);   // html + screenshot em TraceDir
                    }
                    if (dto is not null) yield return dto;
                }
                if (!await HasNextPageAsync(page)) break;
            }
        }
    }

    private async Task<IReadOnlyList<ListingCard>> LoadSearchPageAsync(IPage page, string keyword, int pageNo, CancellationToken ct)
    {
        var def = S.Pages["search"];
        var url = S.BaseUrl + def.Url.Replace("{keyword}", Uri.EscapeDataString(keyword)).Replace("{page}", pageNo.ToString());

        // Interceptação: registra ANTES de navegar; se o site usar XHR de busca, pegamos o JSON cru
        Task<IResponse>? jsonTask = def.Intercept is { } i
            ? page.WaitForResponseAsync(r => new Regex(GlobToRegex(i.UrlGlob)).IsMatch(r.Url) && r.Status == 200, new() { Timeout = 15_000 })
            : null;

        await visit.GotoAsync(page, url, new("Rakumart", "search"), ct);
        await HumanBehavior.ScrollLikeHumanAsync(page, ct, steps: 4);     // dispara lazy-load de cards

        if (jsonTask is not null)
        {
            try { var resp = await jsonTask; return parser.ParseSearchJson(await resp.TextAsync(), def.Intercept!.JsonPath); }
            catch (TimeoutException) { log.LogDebug("Sem XHR de busca para '{Kw}', usando DOM", keyword); }
        }
        return parser.ParseSearchDom(await page.ContentAsync(), S);
    }

    private async Task<SupplierProductDto> ScrapeProductAsync(IPage page, ListingCard card, ScrapeContext ctx, CancellationToken ct)
    {
        await HumanBehavior.MoveMouseAsync(page, ct);
        await visit.GotoAsync(page, card.Url, new("Rakumart", "product"), ct);
        await HumanBehavior.ScrollLikeHumanAsync(page, ct, steps: 3);

        var embedded = await page.EvaluateAsync<string?>("() => { const s = window.__NUXT__ ?? window.__INITIAL_STATE__; return s ? JSON.stringify(s) : null; }");
        var html = await page.ContentAsync();
        var dto = parser.ParseProduct(html, embedded, card.Url, S, DateTimeOffset.UtcNow);

        // Variações que só carregam ao clicar (preço/estoque por SKU): 1 clique por opção, com delay humano, limitado
        if (dto.Variants.Count == 0 && await page.Locate(S.Get("product", "skuOption")).CountAsync() is > 0 and <= opt.Value.MaxSkuClicks)
            dto = dto with { Variants = await parser.ExpandVariantsByClickAsync(page, S, ct) };
        return dto;
    }
}
```
`RakumartOptions`: `MaxSkuClicks = 12`, `DefaultCurrency = CNY`, `ShippingPerKgBrl = null` (se o site não mostrar estimativa, o campo fica `null` e a fase 02 usa tabela própria).

### 5. Parser puro — `Scrapers/Rakumart/RakumartParser.cs`

Usa **AngleSharp** (adicionar `AngleSharp 1.1.2` ao CPM) para HTML e `System.Text.Json` para JSON; nenhuma dependência de Playwright nos métodos `Parse*` (testáveis offline).

```csharp
public sealed class RakumartParser
{
    private static readonly HtmlParser Html = new();

    public IReadOnlyList<ListingCard> ParseSearchJson(string json, string? jsonPath)
    {
        var root = JsonNode.Parse(json)!;
        var arr = JsonPathLite.Select(root, jsonPath ?? "$.data.result") as JsonArray ?? throw new ParseException("rakumart", "search", $"jsonPath {jsonPath} vazio");
        return arr.Select(n => new ListingCard(
            ExternalId: n!["goods_id"]?.ToString() ?? n["goodsId"]?.ToString() ?? throw new ParseException("rakumart", "search", "sem goods_id"),
            Url: $"https://www.rakumart.com.br/product/{n["goods_id"] ?? n["goodsId"]}",
            Title: n["title"]?.ToString(), Price: ParseMoney(n["price"]?.ToString()), ImageUrl: n["imgUrl"]?.ToString())).ToList();
    }

    public IReadOnlyList<ListingCard> ParseSearchDom(string html, SelectorSet s)
    {
        var doc = Html.ParseDocument(html);
        var cards = doc.QuerySelectorAll(s.Get("search", "resultCard").Css!);
        if (cards.Length == 0 && doc.Body?.TextContent.Contains("Nenhum resultado") != true)
            throw new ParseException("rakumart", "search", "0 cards e sem estado vazio — seletor quebrou?", html[..Math.Min(2000, html.Length)]);
        return cards.Select(c =>
        {
            var href = c.QuerySelector(s.Get("search", "cardLink").Css!)?.GetAttribute("href") ?? "";
            return new ListingCard(ExtractId(href), Absolutize(href, s.BaseUrl), c.QuerySelector(s.Get("search", "cardTitle").Css!)?.TextContent.Trim(),
                ParseMoney(c.QuerySelector(s.Get("search", "cardPrice").Css!)?.TextContent), c.QuerySelector("img")?.GetAttribute("src"));
        }).Where(c => !string.IsNullOrEmpty(c.ExternalId)).ToList();
    }

    public SupplierProductDto ParseProduct(string html, string? embeddedJson, string url, SelectorSet s, DateTimeOffset now)
    {
        if (embeddedJson is not null && TryParseProductJson(embeddedJson, url, now, out var fromJson)) return fromJson;
        var doc = Html.ParseDocument(html);
        string Req(string key) => doc.QuerySelector(s.Get("product", key).Css!)?.TextContent.Trim() ?? throw new ParseException("rakumart", "product", $"'{key}' ausente", html[..2000]);

        var title = Req("title");
        var tiers = ParseTiers(doc.QuerySelectorAll(s.Get("product", "priceTier").Css ?? "__none__"));
        if (tiers.Count == 0) tiers = [new(1, ParseMoney(Req("priceBlock")) ?? throw new ParseException("rakumart", "product", "preço ilegível"))];
        var moq = ParseIntNear(doc, "Mínimo") ?? tiers.Min(t => t.MinQty);
        var weight = ParseWeightKg(TextNear(doc, "Peso"));
        var images = doc.QuerySelectorAll(s.Get("product", "images").Css!).Select(i => i.GetAttribute("src") ?? i.GetAttribute("data-src")).Where(x => x is not null).Select(Absolutize).Distinct().ToList()!;
        var variants = ParseSkuTable(doc, s);
        var seller = ParseSeller(doc, s);
        var sold = ParseIntNear(doc, "vendidos");
        var inStock = doc.Body!.TextContent.Contains("Esgotado", StringComparison.OrdinalIgnoreCase) is false;

        return new(PlatformCode.Rakumart, ExtractId(url), url, title, Currency.CNY, tiers.OrderBy(t => t.MinQty).First().Price, tiers, moq, weight,
            images.FirstOrDefault(), images, variants, seller, sold, ParseShipping(TextNear(doc, "Frete estimado")), inStock,
            new JsonObject { ["source"] = "dom", ["selectorsVersion"] = s.Version }, now);
    }

    // Helpers culturais: "¥ 12,50" | "R$ 1.234,56" | "12.5" → decimal; "0,25 kg" | "250 g" → 0.250
    internal static decimal? ParseMoney(string? text) { /* remove símbolo/espaços; se tem ',' e '.' assume pt-BR; só ',' → vírgula decimal; só '.' → ponto decimal */ }
    internal static decimal? ParseWeightKg(string? text) { /* regex (\d+[.,]?\d*)\s*(kg|g) */ }
}
public sealed record ListingCard(string ExternalId, string Url, string? Title, decimal? Price, string? ImageUrl);
```
**Moeda**: se o site exibir apenas BRL convertido, gravar `Currency = BRL` e `Price` em BRL, e registrar em `attributes.priceNote = "brl_converted_by_site"`; o `MarginCalculator` (02-06) já lida com BRL (fx = 1). A decisão fica no `RakumartOptions.DefaultCurrency` após o dia 1.

### 6. Persistência — `Pipeline/SupplierUpsertService.cs` (compartilhado com 01-04)

```csharp
public sealed class SupplierUpsertService(IDbContextFactory<AppDbContext> factory, IFxRateProvider fx, TimeProvider clock, ILogger<SupplierUpsertService> log)
{
    public async Task<long> UpsertAsync(SupplierProductDto d, int? categoryId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var platformId = await db.Platforms.Where(p => p.Code == d.Platform).Select(p => p.Id).FirstAsync(ct);

        long? sellerId = null;
        if (d.Seller is { } s)
        {
            var seller = await db.Sellers.FirstOrDefaultAsync(x => x.PlatformId == platformId && x.ExternalId == s.ExternalId, ct)
                         ?? db.Sellers.Add(new Seller { PlatformId = platformId, ExternalId = s.ExternalId }).Entity;
            seller.Name = s.Name ?? seller.Name; seller.Rating = s.Rating ?? seller.Rating;
            seller.ReviewsCount = s.ReviewsCount ?? seller.ReviewsCount; seller.SalesCount = s.SalesCount ?? seller.SalesCount; seller.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct); sellerId = seller.Id;
        }

        var p = await db.SupplierProducts.Include(x => x.Variants).FirstOrDefaultAsync(x => x.PlatformId == platformId && x.ExternalId == d.ExternalId, ct)
                ?? db.SupplierProducts.Add(new SupplierProduct { PlatformId = platformId, ExternalId = d.ExternalId, Url = d.Url, TitleRaw = d.Title, TitleNormalized = "", Currency = d.Currency }).Entity;
        p.Url = d.Url; p.TitleRaw = d.Title; p.TitleNormalized = TitleNormalizerLite.Normalize(d.Title);
        p.CategoryId = categoryId ?? p.CategoryId; p.SellerId = sellerId ?? p.SellerId;
        p.Moq = d.Moq; p.CurrentPriceOrig = d.Price; p.Currency = d.Currency; p.WeightKg = d.WeightKg ?? p.WeightKg;
        p.ShippingEstimateBrl = d.ShippingEstimateBrl ?? p.ShippingEstimateBrl; p.ImageUrl = d.ImageUrl ?? p.ImageUrl;
        p.Status = d.InStock ? ProductStatus.Active : ProductStatus.OutOfStock; p.LastScrapedAt = d.CapturedAt;
        p.Attributes = MergeAttributes(p.Attributes, d.Attributes, d.PriceTiers, d.Images);   // tiers e galeria vão para attributes jsonb
        await db.SaveChangesAsync(ct);

        // Variantes: upsert por sku; as ausentes viram stock=0 (não deletamos — purchase_order_item referencia)
        foreach (var v in d.Variants)
        {
            var pv = p.Variants.FirstOrDefault(x => x.Sku == v.Sku) ?? db.ProductVariants.Add(new ProductVariant { SupplierProductId = p.Id, Sku = v.Sku }).Entity;
            pv.Options = JsonSerializer.SerializeToDocument(v.Options); pv.PriceOrig = v.Price ?? d.Price; pv.Stock = v.Stock ?? pv.Stock; pv.SelectorHint = v.SelectorHint;
        }
        foreach (var gone in p.Variants.Where(x => d.Variants.All(v => v.Sku != x.Sku))) gone.Stock = 0;

        // price_history a cada captura (§2.2)
        var rate = d.Currency == Currency.BRL ? null : await SafeFxAsync(d.Currency, ct);
        db.PriceHistory.Add(new PriceHistory { EntityType = PriceEntityType.SupplierProduct, EntityId = p.Id, Price = d.Price, Currency = d.Currency,
            PriceBrl = rate is null ? d.Price : decimal.Round(d.Price * rate.Rate, 2), FxRate = rate?.Rate, SoldCount = d.SoldCount, CapturedAt = d.CapturedAt });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return p.Id;
    }
    private async Task<FxRateSnapshot?> SafeFxAsync(Currency c, CancellationToken ct)
    { try { return await fx.GetAsync(c, ct); } catch (FxRateUnavailableException ex) { log.LogWarning(ex, "Sem câmbio; price_brl = price"); return null; } }
}
```
Mapeamento de campos DTO → tabela:

| DTO | Coluna | Regra |
|---|---|---|
| `ExternalId` | `supplier_product.external_id` | id do produto na URL/JSON; chave de upsert com `platform_id` |
| `Price` (menor tier) | `current_price_orig` | numeric(12,4) |
| `PriceTiers`, `Images` | `attributes.priceTiers[]`, `attributes.images[]` | jsonb |
| `Moq` | `moq` | se ausente, `MinQty` do primeiro tier, senão 1 |
| `WeightKg` | `weight_kg` | null preserva o anterior |
| `Seller.*` | `seller.name/rating/reviews_count/sales_count` | null preserva anterior |
| `Variants[]` | `product_variant` | upsert por `sku`; ausentes → `stock=0` |
| captura | `price_history` | sempre 1 linha; `price_brl` via `IFxRateProvider` (00-08) |

### 7. Registro no worker

`Program.cs` (Worker.Supplier): `AddChinaMarketScraping`, `AddChinaMarketSessions`, `AddChinaMarketFx` (00-08, para `IFxRateProvider`), `AddSingleton<RakumartParser>()`, `AddSingleton<IRakumartScraper, RakumartScraper>()`, `AddScoped<SupplierUpsertService>()`, `Configure<RakumartOptions>`. O consumo real é ligado no 01-05.

## Critérios de aceite (Given/When/Then)

1. **Given** fixture `search_fone-tws_p1.html` (DOM), **When** `ParseSearchDom`, **Then** ≥ 20 `ListingCard` com `ExternalId` não vazio, URL absoluta e preço decimal.
2. **Given** fixture `search_fone-tws.json` (XHR interceptado), **When** `ParseSearchJson`, **Then** mesmo conjunto de ids que a fixture DOM equivalente (tolerância: ordem).
3. **Given** fixture `product_with-variants.html`, **When** `ParseProduct`, **Then** título, `Currency=CNY`, `Price` = menor tier, `PriceTiers.Count ≥ 2`, `Moq ≥ 1`, `WeightKg` preenchido, `Variants.Count ≥ 3` com `Options` (`Cor`, `Tamanho`) e `SelectorHint`, `Seller.Name` preenchido, `Images.Count ≥ 2`.
4. **Given** fixture com "Esgotado", **Then** `InStock=false` e o upsert grava `status=OutOfStock`.
5. **Given** HTML de produto sem `h1`/título, **When** `ParseProduct`, **Then** `ParseException` com `HtmlSnippet` (não `NullReferenceException`).
6. **Given** textos `"¥ 12,50"`, `"R$ 1.234,56"`, `"12.5"`, `"0,25 kg"`, `"250 g"`, **When** helpers, **Then** `12.50`, `1234.56`, `12.5`, `0.250`, `0.250`.
7. **Given** mesmo `SupplierProductDto` upsertado 2× com preços 10 e 11, **Then** 1 linha em `supplier_product` (preço 11), 2 linhas em `price_history`, variantes sem duplicar; variante removida na 2ª vez fica com `stock=0`.
8. **Given** `ScrapeContext` com 2 keywords e `MaxPagesPerKeyword=1` rodando contra `IBrowserProvider` com rotas servindo fixtures (`page.RouteAsync("**/search*", …)`), **When** `ScrapeAsync`, **Then** emite itens únicos (sem repetir `ExternalId` entre keywords), chama `Progress.ItemFoundAsync` N vezes e respeita `MaxItemsPerRun`.
9. **Given** rota de produto devolve 403, **When** `ScrapeAsync`, **Then** `BlockedException` sobe e `Progress.BlockDetectedAsync` foi chamado 1×.
10. **Given** `SCRAPER_SMOKE=1`, **When** smoke test, **Then** abre a busca real "fone tws", encontra ≥ 1 card e parseia 1 produto real sem `ParseException` (roda 1× ao dia no Hangfire — fase 06).

## Testes

`tests/ChinaMarket.ScraperTests/Rakumart/` — fixtures em `Fixtures/rakumart/` (ver 01-07 para gravação):

- `RakumartParserTests` (`[Trait("Category","Parser")]`): cenários 1–6 com `[Theory]` sobre todas as fixtures `product_*.html` (garante que nenhuma fixture quebra).
- `RakumartScraperTests` (`[Trait("Category","Browser")]`): cenários 8 e 9 usando Chromium real com `RouteAsync` servindo fixtures — sem internet.
- `SupplierUpsertServiceTests` (`[Trait("Category","Data")]`, Testcontainers Postgres com Timescale): cenário 7 + `PriceBrl_usa_fx_quando_disponivel` (`IFxRateProvider` NSubstitute) + `Sem_fx_grava_price_brl_igual_price_e_loga_warning`.
- `RakumartSmokeTests` (`[Trait("Category","Smoke")]`, `Skip` se `SCRAPER_SMOKE != "1"`): cenário 10.

## Definition of Done (checklist)

- [ ] Reconhecimento do dia 1 documentado em `docs/sites/rakumart.md` (endpoints XHR, ids, moeda, prints) e `rakumart.selectors.json` com `version` atualizada e hipóteses confirmadas/ajustadas
- [ ] `IRakumartScraper`/`RakumartScraper` com navegação orgânica, interceptação JSON com fallback DOM, paginação, limites e tratamento `Blocked`/`Parse`
- [ ] `RakumartParser` puro (AngleSharp) + helpers culturais; `SupplierProductDto`/`VariantDto`/`SellerDto`/`PriceTierDto`
- [ ] `SupplierUpsertService` com transação, upsert por `(platform_id, external_id)`, variantes por `sku`, `price_history` com `price_brl`
- [ ] ≥ 6 fixtures (2 busca DOM, 1 busca JSON, 3 produto) commitadas e testes `Category=Parser` verdes
- [ ] Testes `Category=Browser` e `Category=Data` verdes; smoke gated
- [ ] Artefatos de falha (html + screenshot) gravados em `TraceDir/{runId}/` quando `ParseException`
- [ ] `grep -rn "Locator(\"" src/ChinaMarket.Worker.Supplier` = 0 (seletores só via JSON); `dotnet build -warnaserror` verde

## Riscos e observações

- **Estrutura desconhecida**: todos os seletores são hipóteses. O custo real do spec está no dia 1; se a Rakumart usar SPA com API JSON limpa, o parser DOM vira fallback e a estimativa cai ~1 d. Se exigir login para ver preço, criar `platform_account` e ligar `RequiresAccount=true` (01-02) — o login automatizado é da fase 05, então interinamente o `storageState` é gravado manualmente via `SelectorProbe --login` (abre headed, humano loga, salva cifrado).
- **Preço por faixa**: o "preço" único em `current_price_orig` é o do menor tier (MOQ). A fase 02 deve usar `attributes.priceTiers` para calcular custo na quantidade desejada — deixar nota no spec 02-06.
- **Moeda exibida convertida** pelo site com spread próprio: se só BRL estiver visível, a margem calculada herda o spread da Rakumart (conservador, aceitável).
- **Peso ausente** em muitos anúncios 1688 espelhados → `weight_kg=null`; a fase 02 precisa de peso médio por categoria (`category.default_weight_kg`) como fallback — registrar como tarefa no 02-06.
- **Volume**: 10 categorias × ~5 keywords × 5 páginas × ~40 cards = até 10 000 páginas de produto por run — inviável a 1 req/2 s. Limitar `MaxItemsPerRun=500` por padrão e priorizar re-scrape de produtos já matcheados (fase 03/06). Registrado em `ScrapeLimits`.
- **AngleSharp no CPM**: novo pacote (`AngleSharp 1.1.2`) — adicionar em `Directory.Packages.props` (00-01), nunca no `.csproj`.

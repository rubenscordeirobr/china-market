# 02-02 — Mercado Livre: scraper Playwright de fallback (feature flag)

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | playwright-scraper |
| Depende de | 01-01 (Scraping.Core: BlockDetector, DomainThrottle, HumanDelay), 01-02 (SessionManager + proxy pool), 01-07 (padrão de fixtures HAR), 02-01 (API oficial — define os DTOs) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Implementar `MercadoLivreScraper` (Playwright) em `src/ChinaMarket.Scraping.Core/Marketplaces/MercadoLivre/Scraper/`, acionado **somente** quando `MercadoLivre:UseScraperFallback = true` ou quando a API oficial não retornar um campo necessário (`sold_quantity`), para complementar `MarketplaceListingDto` a partir da página pública do anúncio e, opcionalmente, da página de busca. Deve obedecer ≤ 1 req/3 s, proxies residenciais BR, seletores externos em JSON.

## Contexto

- `docs/arquitetura.md` §5.2 (Mercado Livre): "Scraping Playwright só como fallback com proxies residenciais BR, ≤ 1 req/3 s".
- §5.1 camadas 1–5 e §5.3 (`PlaywrightSessionFactory`, `DomainThrottle`, `BlockDetector`); regras operacionais: "Todos os seletores ficam em arquivos `selectors.{site}.json` versionados; teste smoke diário".
- §9 risco "Mudança de DOM": seletores externos + fixtures.
- Agente `playwright-scraper`: "nenhum seletor hard-coded em C#", "Prefira interceptar JSON", "XPath absoluto é proibido".

## Escopo

**Dentro**
- `IMercadoLivreScraper` com `EnrichItemAsync(externalId)` (página do produto → `sold_quantity`, `rating`, `reviews_count`, `listing_type` inferido, `free_shipping`) e `SearchAsync(query, maxPages)` (lista de busca → ids, título, preço, permalink).
- Preferência por JSON embutido: a página do item expõe `window.__PRELOADED_STATE__` (nome a confirmar na captura HAR); o scraper tenta extrair esse JSON via `page.EvaluateAsync` antes de cair no DOM.
- `Selectors/mercadolivre.selectors.json` + `MercadoLivreHtmlParser` puro (AngleSharp) testável offline.
- Feature flag + política de decisão (`MercadoLivreSourceResolver`): API → fallback por campo.
- Throttle dedicado `mercadolivre.com.br` configurado para 1 token / 3 s.

**Fora**
- Login no ML, páginas de perguntas/avaliações detalhadas, compra. Persistência (02-04).

## Tarefas

### 1. Throttle e opções

Em `appsettings.Worker.Marketplace.json`:
```json
"Throttle": { "Domains": { "mercadolivre.com.br": { "TokensPerPeriod": 1, "PeriodSeconds": 3, "Burst": 1 } } },
"MercadoLivre": { "UseScraperFallback": false, "FallbackWhenSoldQuantityMissing": true, "ScraperMaxPagesPerQuery": 2 }
```
O `DomainThrottle` (01-01) lê `Throttle:Domains` — apenas adicionar a entrada. Confirmar que `api.mercadolibre.com` **não** está no throttle de 3 s (o rate limiter da API é o do 02-01).

### 2. Seletores externos

`src/ChinaMarket.Scraping.Core/Selectors/mercadolivre.selectors.json` (copiado para output, `Content` + `PreserveNewest`):
```json
{
  "version": "2026-08-20",
  "search": {
    "resultCard": "li.ui-search-layout__item",
    "title": "h2.ui-search-item__title, a.poly-component__title",
    "link": "a.ui-search-link, a.poly-component__title",
    "priceFraction": "span.andes-money-amount__fraction",
    "priceCents": "span.andes-money-amount__cents",
    "nextPage": "a[title='Seguinte'], li.andes-pagination__button--next a"
  },
  "item": {
    "preloadedStateScript": "script:contains('__PRELOADED_STATE__')",
    "title": "h1.ui-pdp-title",
    "soldSubtitle": "span.ui-pdp-subtitle",
    "ratingValue": "span.ui-pdp-review__rating, p.ui-review-capability__rating__average",
    "reviewsCount": "span.ui-pdp-review__amount, p.ui-review-capability__rating__label",
    "priceFraction": "div.ui-pdp-price__second-line span.andes-money-amount__fraction",
    "priceCents": "div.ui-pdp-price__second-line span.andes-money-amount__cents",
    "freeShipping": "p.ui-pdp-media__title:has-text('Frete grátis'), .ui-pdp-shipping-summary:has-text('grátis')",
    "sellerLink": "a[href*='/perfil/'], a[href*='/_CustId_']",
    "captchaMarker": "form[action*='captcha'], iframe[src*='recaptcha']"
  },
  "regex": {
    "soldCount": "(?<n>[\\d\\.]+)\\s*(mil)?\\s*vendid",
    "itemIdFromUrl": "MLB-?(?<id>\\d{6,})",
    "sellerIdFromUrl": "_CustId_(?<id>\\d+)"
  }
}
```
Carregado por `SelectorsProvider.Get("mercadolivre")` (01-01) — o JSON é a fonte única; o parser recebe um `MercadoLivreSelectors` tipado.

### 3. Parser puro

`Marketplaces/MercadoLivre/Scraper/MercadoLivreHtmlParser.cs`
```csharp
public sealed record MlItemPageData(string ExternalId, string Title, decimal? PriceBrl, int? SoldCount,
                                    decimal? Rating, int? ReviewsCount, bool FreeShipping, string? SellerExternalId);

public sealed class MercadoLivreHtmlParser(MercadoLivreSelectors sel)
{
    private static readonly IHtmlParser Html = new HtmlParser();

    public MlItemPageData ParseItem(string html, string url)
    {
        var doc = Html.ParseDocument(html);
        var id = Regex.Match(url, sel.Regex.ItemIdFromUrl).Groups["id"].Value is { Length: > 0 } m ? $"MLB{m}" : throw new ParseException("id não encontrado na URL");

        var sold = ParseSold(doc.QuerySelector(sel.Item.SoldSubtitle)?.TextContent);
        var price = ParsePrice(doc.QuerySelector(sel.Item.PriceFraction)?.TextContent, doc.QuerySelector(sel.Item.PriceCents)?.TextContent);
        var rating = ParseDecimal(doc.QuerySelector(sel.Item.RatingValue)?.TextContent);
        var reviews = ParseInt(doc.QuerySelector(sel.Item.ReviewsCount)?.TextContent);
        var seller = doc.QuerySelector(sel.Item.SellerLink)?.GetAttribute("href") is { } href
            ? Regex.Match(href, sel.Regex.SellerIdFromUrl).Groups["id"].Value : null;

        return new(id, doc.QuerySelector(sel.Item.Title)?.TextContent.Trim() ?? "", price, sold, rating, reviews,
                   doc.QuerySelector(sel.Item.FreeShipping) is not null, string.IsNullOrEmpty(seller) ? null : seller);
    }

    // "+1000 vendidos" → 1000 ; "+5mil vendidos" → 5000 ; "Novo | 37 vendidos" → 37 ; "Novo" → null
    internal int? ParseSold(string? text)
    {
        if (text is null) return null;
        var m = Regex.Match(text.ToLowerInvariant(), sel.Regex.SoldCount);
        if (!m.Success) return null;
        var n = int.Parse(m.Groups["n"].Value.Replace(".", ""), CultureInfo.InvariantCulture);
        return m.Value.Contains("mil") ? n * 1000 : n;
    }

    private static decimal? ParsePrice(string? fraction, string? cents)
    {
        if (string.IsNullOrWhiteSpace(fraction)) return null;
        var f = decimal.Parse(fraction.Replace(".", ""), CultureInfo.InvariantCulture);
        var c = string.IsNullOrWhiteSpace(cents) ? 0 : decimal.Parse(cents, CultureInfo.InvariantCulture) / 100m;
        return f + c;
    }
}
```
Também `ParseSearch(html)` → `IReadOnlyList<(string ExternalId, string Title, decimal Price, string Url)>`.

### 4. Scraper Playwright

`Marketplaces/MercadoLivre/Scraper/MercadoLivreScraper.cs`
```csharp
public interface IMercadoLivreScraper
{
    Task<MlItemPageData> EnrichItemAsync(string externalId, string url, CancellationToken ct);
    Task<IReadOnlyList<MlSearchHit>> SearchAsync(string query, int maxPages, CancellationToken ct);
}

public sealed class MercadoLivreScraper(ISessionManager sessions, IBrowserProvider browsers, DomainThrottle throttle,
    BlockDetector blocks, MercadoLivreHtmlParser parser, ILogger<MercadoLivreScraper> log) : IMercadoLivreScraper
{
    private const string Domain = "mercadolivre.com.br";

    public async Task<MlItemPageData> EnrichItemAsync(string externalId, string url, CancellationToken ct)
    {
        var session = await sessions.AcquireAsync(PlatformCode.MercadoLivre, SessionPurpose.Scrape, ct); // proxy residencial BR
        var outcome = SessionOutcome.Ok;
        try
        {
            await using var context = await browsers.CreateContextAsync(session, ct);
            var page = await context.NewPageAsync();
            await page.RouteAsync("**/*.{png,jpg,jpeg,webp,gif,woff,woff2,mp4}", r => r.AbortAsync()); // economiza banda de proxy

            await throttle.WaitAsync(Domain, ct);
            await HumanDelay.Random(1500, 6000, ct);
            var resp = await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45_000 });
            var html = await page.ContentAsync();

            var signal = blocks.Inspect(resp, html);
            if (signal is BlockSignal.HardBlock or BlockSignal.Captcha) { outcome = SessionOutcome.Blocked; throw new BlockedException(Domain, signal); }

            await page.Mouse.WheelAsync(0, Random.Shared.Next(400, 1200));                // comportamento humano
            var data = parser.ParseItem(await page.ContentAsync(), page.Url);
            if (data.PriceBrl is null && data.SoldCount is null) { outcome = SessionOutcome.Suspicious; throw new ParseException($"DOM vazio para {externalId}"); }
            return data;
        }
        catch (TimeoutException) { outcome = SessionOutcome.NetworkError; throw; }
        finally { await sessions.ReleaseAsync(session, outcome, ct); }
    }
}
```
`SearchAsync` navega `https://lista.mercadolivre.com.br/{query-slug}` e segue `nextPage` até `maxPages`, com o mesmo padrão throttle → goto → inspect → parse.

### 5. Resolver API × scraper

`Marketplaces/MercadoLivre/MercadoLivreSourceResolver.cs`
```csharp
public sealed class MercadoLivreSourceResolver(IMercadoLivreApiClient api, IMercadoLivreScraper scraper,
                                               IOptionsMonitor<MercadoLivreOptions> opt, TimeProvider clock)
{
    public async Task<MarketplaceListingDto> ResolveAsync(MlItem item, CancellationToken ct)
    {
        var dto = MercadoLivreMapper.ToListing(item, clock.GetUtcNow());
        var o = opt.CurrentValue;
        var needsFallback = o.UseScraperFallback || (o.FallbackWhenSoldQuantityMissing && dto.SoldCount is null);
        if (!needsFallback) return dto;

        var page = await scraper.EnrichItemAsync(dto.ExternalId, dto.Url, ct);
        return dto with
        {
            SoldCount = page.SoldCount ?? dto.SoldCount,
            Rating = page.Rating,
            PriceBrl = page.PriceBrl ?? dto.PriceBrl,
            Attributes = new Dictionary<string, string>(dto.Attributes) { ["sold_source"] = page.SoldCount is null ? "unknown" : "page", ["reviews_count"] = page.ReviewsCount?.ToString() ?? "" }
        };
    }
}
```
`IOptionsMonitor` permite ligar a flag sem restart (reload de `appsettings`).

### 6. Fixtures e smoke

- `tests/ChinaMarket.ScraperTests/Fixtures/mercadolivre/item_fone-tws.html`, `item_sem-vendas.html`, `item_5mil-vendidos.html`, `search_page1.html`, `blocked_captcha.html`.
- Smoke diário (Hangfire, `[Trait("Category","Smoke")]`): abre 1 item real, valida `PriceBrl != null` e `Title.Length > 5`; em falha, alerta (canal definido em 00-08/06-x).

## Critérios de aceite

- **Given** `UseScraperFallback=false` e item da API com `sold_quantity=120` **When** `ResolveAsync` **Then** nenhuma sessão Playwright é adquirida.
- **Given** `sold_quantity=null` e `FallbackWhenSoldQuantityMissing=true` **When** `ResolveAsync` **Then** `EnrichItemAsync` é chamado 1 vez e `SoldCount` vem da página.
- **Given** 5 chamadas consecutivas a `EnrichItemAsync` **Then** intervalo mínimo entre `GotoAsync` ≥ 3 s (log do throttle).
- **Given** resposta 403 ou `captchaMarker` presente **Then** `BlockedException`, sessão liberada com `Blocked`, proxy marcado.
- **Given** fixture `item_5mil-vendidos.html` **Then** `SoldCount == 5000`; `item_sem-vendas.html` → `null`; preço "R$ 1.299,90" → `1299.90m`.
- **Given** mudança no arquivo `mercadolivre.selectors.json` **Then** não há recompilação necessária (arquivo de conteúdo lido em runtime).

## Testes

- `MercadoLivreHtmlParserTests` (offline, fixtures acima): `ParseSold_Variants` (Theory com "+1000 vendidos", "+5mil vendidos", "37 vendidos", "Novo"), `ParseItem_ExtractsSeller`, `ParseSearch_ReturnsCards`.
- `MercadoLivreSourceResolverTests` com `NSubstitute` para API e scraper: `NoFallbackWhenSoldPresent`, `FallbackWhenSoldMissing`, `FlagForcesFallback`.
- `MercadoLivreScraperTests` com `IBrowserProvider` falso servindo fixture via `page.RouteAsync("**", r => r.FulfillAsync(html))`: `Blocked_ReleasesSessionAsBlocked`, `EmptyDom_ThrowsParseException`.
- `[Trait("Category","Smoke")] RealItem_Parses` com `SCRAPER_SMOKE=1`.

## Definition of Done

- [ ] `mercadolivre.selectors.json` versionado; nenhum seletor literal em `.cs` (`grep -n "ui-pdp" src/**/*.cs` vazio).
- [ ] Parser, scraper, resolver e flag implementados e registrados em `AddMercadoLivreScraper()`.
- [ ] Throttle `mercadolivre.com.br` = 1/3 s configurado e coberto por teste.
- [ ] Fixtures HTML gravadas (HAR via `context.RouteFromHARAsync` ou `ContentAsync`) e testes offline verdes.
- [ ] Smoke test registrado no Hangfire (cron diário 06:00 BRT) e desligado por padrão em dev.
- [ ] `dotnet build src/ChinaMarket.Scraping.Core src/ChinaMarket.Worker.Marketplace` sem warnings.

## Riscos e observações

- ML usa Akamai-like; datacenter IPs são bloqueados quase sempre — o `SessionManager` deve recusar proxies `type=datacenter` para `PlatformCode.MercadoLivre`.
- A página de item usa layouts A/B (`ui-pdp` vs `poly-component`); os seletores listam ambos com vírgula. Quando o smoke falhar, atualizar o JSON e a fixture no mesmo PR.
- Volume: o fallback não deve ser usado para busca em massa (≤ 1 req/3 s = ~1.200 páginas/h no máximo teórico; na prática limitar a 300 itens/run via `ScrapeRequested.MaxItems`).
- Termos de uso: scraping é tolerado para dados públicos mas proibido pelo ToS; manter a API como caminho principal (§5.4).

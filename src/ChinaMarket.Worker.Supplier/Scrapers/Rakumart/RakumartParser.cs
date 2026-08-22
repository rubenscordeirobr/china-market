using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Parsing;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.Rakumart;

/// <summary>
/// Parser <b>puro</b> do Rakumart: AngleSharp para HTML e System.Text.Json para JSON —
/// os métodos <c>Parse*</c> não dependem de Playwright e são testáveis offline com fixtures.
/// Seletores vêm exclusivamente de <c>Selectors/rakumart.selectors.json</c>.
/// ATENÇÃO: estrutura baseada nas HIPÓTESES do spec 01-03 — reconhecimento dia 1 pendente
/// (ver docs/sites/rakumart.md).
/// </summary>
public sealed partial class RakumartParser
{
    private const string Site = "rakumart";
    private static readonly HtmlParser Html = new();

    /// <summary>
    /// Parseia o JSON da XHR de busca interceptada. Estrutura HIPÓTESE: itens com
    /// <c>goods_id</c>/<c>goodsId</c>, <c>title</c>, <c>price</c>, <c>imgUrl</c>.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public IReadOnlyList<ListingCard> ParseSearchJson(string json, string? jsonPath, string baseUrl)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ParseException(Site, "search", $"JSON de busca malformado: {ex.Message}", Snippet(json));
        }

        var arr = JsonPathLite.Select(root, jsonPath ?? "$.data.result") as JsonArray
            ?? throw new ParseException(Site, "search", $"jsonPath '{jsonPath}' vazio ou não é array", Snippet(json));

        var cards = new List<ListingCard>(arr.Count);
        foreach (var n in arr)
        {
            if (n is null)
                continue;
            var id = n["goods_id"]?.ToString() ?? n["goodsId"]?.ToString()
                ?? throw new ParseException(Site, "search", "item sem goods_id", Snippet(n.ToJsonString()));
            cards.Add(new ListingCard(
                id,
                Absolutize($"/product/{id}", baseUrl)!,
                n["title"]?.ToString(),
                MoneyParser.ParseMoney(n["price"]?.ToString()),
                n["imgUrl"]?.ToString() ?? n["imageUrl"]?.ToString()));
        }

        return cards;
    }

    /// <summary>Parseia a página de busca renderizada (fallback quando não há XHR de listagem).</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public IReadOnlyList<ListingCard> ParseSearchDom(string html, SelectorSet s)
    {
        var doc = Html.ParseDocument(html);
        var cards = doc.QuerySelectorAll(s.Get("search", "resultCard").Css!);
        var emptyMarker = s.Get("search", "emptyState").Text ?? "Nenhum resultado";
        if (cards.Length == 0)
        {
            return doc.Body?.TextContent.Contains(emptyMarker, StringComparison.OrdinalIgnoreCase) == true
                ? []
                : throw new ParseException(Site, "search", "0 cards e sem estado vazio — seletor quebrou?", Snippet(html));
        }

        var linkDef = s.Get("search", "cardLink");
        var imageDef = s.Get("search", "cardImage");
        var result = new List<ListingCard>(cards.Length);
        foreach (var c in cards)
        {
            var href = c.QuerySelector(linkDef.Css!)?.GetAttribute(linkDef.Attr ?? "href") ?? string.Empty;
            var id = ExtractId(href);
            if (string.IsNullOrEmpty(id))
                continue;
            result.Add(new ListingCard(
                id,
                Absolutize(href, s.BaseUrl)!,
                c.QuerySelector(s.Get("search", "cardTitle").Css!)?.TextContent.Trim(),
                MoneyParser.ParseMoney(c.QuerySelector(s.Get("search", "cardPrice").Css!)?.TextContent),
                Absolutize(c.QuerySelector(imageDef.Css!)?.GetAttribute(imageDef.Attr ?? "src"), s.BaseUrl)));
        }

        return result;
    }

    /// <summary>
    /// Parseia a página de produto. Prefere o estado embutido (<c>__NUXT__</c>/<c>__INITIAL_STATE__</c>)
    /// quando reconhecível; senão cai para o DOM.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public SupplierProductDto ParseProduct(
        string html, string? embeddedJson, string url, SelectorSet s, DateTimeOffset now, Currency currency = Currency.CNY)
    {
        if (embeddedJson is not null && TryParseProductJson(embeddedJson, url, s, now, currency, out var fromJson))
            return fromJson;

        var doc = Html.ParseDocument(html);

        var title = doc.QuerySelector(s.Get("product", "title").Css!)?.TextContent.Trim();
        if (string.IsNullOrWhiteSpace(title))
            throw new ParseException(Site, "product", "'title' ausente", Snippet(html));

        var tiers = ParseTiers(doc, s);
        if (tiers.Count == 0)
        {
            var single = MoneyParser.ParseMoney(doc.QuerySelector(s.Get("product", "priceBlock").Css!)?.TextContent)
                ?? throw new ParseException(Site, "product", "preço ilegível", Snippet(html));
            tiers = [new PriceTierDto(1, single)];
        }

        var moq = ParseIntNear(doc, s.Get("product", "moq").Text!) ?? tiers.Min(t => t.MinQty);
        var weight = MoneyParser.ParseWeightKg(TextNear(doc, s.Get("product", "weight").Text!));
        var imagesDef = s.Get("product", "images");
        var images = doc.QuerySelectorAll(imagesDef.Css!)
            .Select(i => Absolutize(i.GetAttribute(imagesDef.Attr ?? "src"), s.BaseUrl))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var variants = ParseSkuTable(doc, s);
        var seller = ParseSeller(doc, s);
        var sold = ParseIntNear(doc, s.Get("product", "soldCount").Text!);
        var shipping = MoneyParser.ParseMoney(TextNear(doc, s.Get("product", "shippingEst").Text!));
        var outOfStockMarker = s.Get("product", "outOfStock").Text!;
        var inStock = doc.Body?.TextContent.Contains(outOfStockMarker, StringComparison.OrdinalIgnoreCase) != true;

        var ordered = tiers.OrderBy(t => t.MinQty).ToList();
        return new SupplierProductDto(
            PlatformCode.Rakumart, ExtractIdOrThrow(url, html), url, title, currency,
            ordered[0].Price, ordered, Math.Max(1, moq), weight,
            images.FirstOrDefault(), images, variants, seller, sold, shipping, inStock,
            BuildAttributes("dom", s.Version, currency), now);
    }

    /// <summary>
    /// Expande variações que só carregam ao clicar (1 clique por opção, com delay humano,
    /// limitado a <paramref name="maxClicks"/>). Único método do parser que toca Playwright.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public async Task<IReadOnlyList<VariantDto>> ExpandVariantsByClickAsync(
        IPage page, SelectorSet s, int maxClicks, CancellationToken ct)
    {
        var options = page.Locate(s.Get("product", "skuOption"));
        var priceBlock = page.Locate(s.Get("product", "priceBlock"));
        var count = Math.Min(await options.CountAsync(), maxClicks);
        var variants = new List<VariantDto>(count);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var option = options.Nth(i);
            var label = (await option.TextContentAsync())?.Trim();
            if (string.IsNullOrEmpty(label))
                continue;
            await option.ClickAsync();
            await HumanDelay.RandomAsync(300, 900, ct);
            var price = MoneyParser.ParseMoney(await priceBlock.First.TextContentAsync());
            variants.Add(new VariantDto(
                label, new Dictionary<string, string>(StringComparer.Ordinal) { ["Opção"] = label },
                price, null, $"Opção={label}", null));
        }

        return variants;
    }

    /// <summary>Extrai o id do produto de uma URL (<c>/product/{id}</c> ou <c>?goods_id={id}</c>).</summary>
    internal static string ExtractId(string url)
    {
        var m = ProductIdRegex().Match(url);
        return m.Success ? m.Groups["id"].Value : string.Empty;
    }

    private static string ExtractIdOrThrow(string url, string html)
    {
        var id = ExtractId(url);
        return string.IsNullOrEmpty(id)
            ? throw new ParseException(Site, "product", $"URL sem id reconhecível: {url}", Snippet(html))
            : id;
    }

    /// <summary>
    /// Estado embutido (HIPÓTESE): <c>goodsDetail</c> (direto ou sob <c>data</c>) com
    /// <c>goodsId,title,priceRanges[{beginAmount,price}],moq,weight,images[],skus[{skuId,specs,price,amountOnSale,imgUrl}],
    /// shop{shopId,name,rating,reviewsCount,soldCount},sellCount,shippingEstimate</c>.
    /// Estrutura não reconhecida → <c>false</c> (cai para o DOM).
    /// </summary>
    private static bool TryParseProductJson(
        string embeddedJson, string url, SelectorSet s, DateTimeOffset now, Currency currency,
        out SupplierProductDto dto)
    {
        dto = null!;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(embeddedJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        var detail = JsonPathLite.Select(root, "$.goodsDetail") ?? JsonPathLite.Select(root, "$.data.goodsDetail");
        if (detail is not JsonObject d)
            return false;

        var title = d["title"]?.ToString();
        var externalId = d["goodsId"]?.ToString() ?? ExtractId(url);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrEmpty(externalId))
            return false;

        var tiers = new List<PriceTierDto>();
        if (d["priceRanges"] is JsonArray ranges)
        {
            foreach (var r in ranges)
            {
                var price = MoneyParser.ParseMoney(r?["price"]?.ToString());
                if (price is not null)
                    tiers.Add(new PriceTierDto(MoneyParser.ParseIntLoose(r?["beginAmount"]?.ToString()) ?? 1, price.Value));
            }
        }

        if (tiers.Count == 0)
        {
            var single = MoneyParser.ParseMoney(d["price"]?.ToString());
            if (single is null)
                return false;
            tiers.Add(new PriceTierDto(1, single.Value));
        }

        var images = (d["images"] as JsonArray)?.Select(i => i?.ToString()).OfType<string>().ToList() ?? [];

        var variants = new List<VariantDto>();
        if (d["skus"] is JsonArray skus)
        {
            foreach (var sku in skus.OfType<JsonObject>())
            {
                var options = (sku["specs"] as JsonObject)?
                    .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? string.Empty, StringComparer.Ordinal)
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
                var hint = options.Count > 0
                    ? string.Join(';', options.Select(kv => $"{kv.Key}={kv.Value}"))
                    : null;
                variants.Add(new VariantDto(
                    sku["skuId"]?.ToString() ?? hint ?? Guid.NewGuid().ToString("N"),
                    options,
                    MoneyParser.ParseMoney(sku["price"]?.ToString()),
                    MoneyParser.ParseIntLoose(sku["amountOnSale"]?.ToString()),
                    hint,
                    sku["imgUrl"]?.ToString()));
            }
        }

        SellerDto? seller = null;
        if (d["shop"] is JsonObject shop && shop["shopId"]?.ToString() is { Length: > 0 } shopId)
        {
            seller = new SellerDto(
                shopId,
                shop["name"]?.ToString(),
                MoneyParser.ParseMoney(shop["rating"]?.ToString()),
                MoneyParser.ParseIntLoose(shop["reviewsCount"]?.ToString()),
                MoneyParser.ParseIntLoose(shop["soldCount"]?.ToString()));
        }

        var inStock = variants.Count == 0 || variants.Any(v => v.Stock is null or > 0);
        var ordered = tiers.OrderBy(t => t.MinQty).ToList();
        dto = new SupplierProductDto(
            PlatformCode.Rakumart, externalId, url, title, currency,
            ordered[0].Price, ordered,
            MoneyParser.ParseIntLoose(d["moq"]?.ToString()) ?? ordered[0].MinQty,
            MoneyParser.ParseWeightKg(d["weight"]?.ToString() is { } w ? $"{w} kg" : null),
            images.FirstOrDefault(), images, variants, seller,
            MoneyParser.ParseIntLoose(d["sellCount"]?.ToString()),
            MoneyParser.ParseMoney(d["shippingEstimate"]?.ToString()),
            inStock,
            BuildAttributes("embedded", s.Version, currency), now);
        return true;
    }

    private static List<PriceTierDto> ParseTiers(IDocument doc, SelectorSet s)
    {
        var tierCss = s.Get("product", "priceTier").Css;
        if (tierCss is null)
            return [];

        var qtyCss = s.Get("product", "tierQty").Css!;
        var priceCss = s.Get("product", "tierPrice").Css!;
        var tiers = new List<PriceTierDto>();
        foreach (var el in doc.QuerySelectorAll(tierCss))
        {
            var price = MoneyParser.ParseMoney(el.QuerySelector(priceCss)?.TextContent);
            if (price is null)
                continue;
            tiers.Add(new PriceTierDto(MoneyParser.ParseIntLoose(el.QuerySelector(qtyCss)?.TextContent) ?? 1, price.Value));
        }

        return tiers;
    }

    private static List<VariantDto> ParseSkuTable(IDocument doc, SelectorSet s)
    {
        var rowCss = s.Get("product", "skuTable").Css;
        if (rowCss is null)
            return [];

        var skuDef = s.Get("product", "skuRowSku");
        var optionDef = s.Get("product", "skuRowOption");
        var priceDef = s.Get("product", "skuRowPrice");
        var stockDef = s.Get("product", "skuRowStock");
        var imageDef = s.Get("product", "skuRowImage");

        var variants = new List<VariantDto>();
        foreach (var row in doc.QuerySelectorAll(rowCss))
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var opt in row.QuerySelectorAll(optionDef.Css!))
            {
                var name = opt.GetAttribute(optionDef.Attr ?? "data-name");
                if (!string.IsNullOrEmpty(name))
                    options[name] = opt.TextContent.Trim();
            }

            var hint = options.Count > 0 ? string.Join(';', options.Select(kv => $"{kv.Key}={kv.Value}")) : null;
            var sku = row.GetAttribute(skuDef.Attr ?? "data-sku")
                ?? row.QuerySelector(skuDef.Css!)?.GetAttribute(skuDef.Attr ?? "data-sku")
                ?? hint;
            if (sku is null)
                continue;

            variants.Add(new VariantDto(
                sku,
                options,
                MoneyParser.ParseMoney(row.QuerySelector(priceDef.Css!)?.TextContent),
                MoneyParser.ParseIntLoose(row.QuerySelector(stockDef.Css!)?.TextContent),
                hint,
                row.QuerySelector(imageDef.Css!)?.GetAttribute(imageDef.Attr ?? "src")));
        }

        return variants;
    }

    private static SellerDto? ParseSeller(IDocument doc, SelectorSet s)
    {
        var name = doc.QuerySelector(s.Get("product", "sellerName").Css!)?.TextContent.Trim();
        var linkDef = s.Get("product", "sellerLink");
        var href = doc.QuerySelector(linkDef.Css!)?.GetAttribute(linkDef.Attr ?? "href");
        var externalId = href is null ? null : SellerIdRegex().Match(href) is { Success: true } m ? m.Groups["id"].Value : null;
        externalId ??= string.IsNullOrWhiteSpace(name) ? null : name!.ToLowerInvariant();
        if (externalId is null)
            return null;

        return new SellerDto(
            externalId,
            name,
            MoneyParser.ParseMoney(doc.QuerySelector(s.Get("product", "sellerRating").Css!)?.TextContent),
            ParseIntNear(doc, s.Get("product", "sellerReviews").Text!),
            null);
    }

    /// <summary>Texto do elemento folha que contém <paramref name="marker"/> (sobe 1 nível se a folha não tiver dígitos).</summary>
    private static string? TextNear(IDocument doc, string marker)
    {
        var el = doc.All.FirstOrDefault(e =>
            e.ChildElementCount == 0 && e.TextContent.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (el is null)
            return null;
        var text = el.TextContent.Trim();
        if (!text.Any(char.IsAsciiDigit) && el.ParentElement is { } parent)
            text = parent.TextContent.Trim();
        return text;
    }

    private static int? ParseIntNear(IDocument doc, string marker) => MoneyParser.ParseIntLoose(TextNear(doc, marker));

    private static JsonObject BuildAttributes(string source, string selectorsVersion, Currency currency)
    {
        var attrs = new JsonObject { ["source"] = source, ["selectorsVersion"] = selectorsVersion };
        if (currency == Currency.BRL)
            attrs["priceNote"] = "brl_converted_by_site";
        return attrs;
    }

    private static string? Absolutize(string? href, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(href))
            return null;
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return href;
        if (href.StartsWith("//", StringComparison.Ordinal))
            return "https:" + href;
        return baseUrl.TrimEnd('/') + (href.StartsWith('/') ? href : "/" + href);
    }

    private static string Snippet(string content) => content[..Math.Min(2000, content.Length)];

    [GeneratedRegex(@"(?:/product/|[?&]goods_id=)(?<id>[A-Za-z0-9_-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ProductIdRegex();

    [GeneratedRegex(@"/(?:shop|store)/(?<id>[A-Za-z0-9_-]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SellerIdRegex();
}

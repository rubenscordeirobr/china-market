using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.Parsing;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>
/// Parser <b>puro</b> do AliExpress: só JSON (System.Text.Json) — testável offline com fixtures,
/// sem Playwright. Caminhos baseados nas HIPÓTESES do spec 01-04 (reconhecimento dia 1 pendente,
/// ver docs/sites/aliexpress.md): <c>productInfoComponent.subject</c>, <c>priceComponent</c>,
/// <c>skuComponent</c>, <c>sellerComponent</c> etc.
/// </summary>
public sealed partial class AliExpressParser(IOptions<AliExpressOptions> opt)
{
    private const string Site = "aliexpress";
    private static readonly string[] ShipsFromNames = ["Enviar de", "Ships From"];

    /// <summary>
    /// Parseia a listagem de busca: XHR <c>/fn/search-pc/index</c> (objeto com
    /// <c>mods.itemList.content[]</c>) ou JSON embutido (o caminho de <c>embedded.globals</c> já
    /// resolve no array de itens).
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public IReadOnlyList<ListingCard> ParseSearch(string json, string source, string baseUrl)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ParseException(Site, "search", $"JSON de busca ({source}) malformado: {ex.Message}", Snippet(json));
        }

        var arr = root as JsonArray
            ?? JsonPathLite.Select(root, "$.mods.itemList.content") as JsonArray
            ?? JsonPathLite.Select(root, "$.data.root.fields.mods.itemList.content") as JsonArray
            ?? throw new ParseException(Site, "search",
                $"({source}) sem mods.itemList.content — mudou a estrutura?", Snippet(json));

        var cards = new List<ListingCard>(arr.Count);
        foreach (var n in arr.OfType<JsonObject>())
        {
            var id = n["productId"]?.ToString();
            if (string.IsNullOrEmpty(id))
                continue;
            cards.Add(new ListingCard(
                id,
                $"{baseUrl.TrimEnd('/')}/item/{id}.html",
                n["title"]?["displayTitle"]?.ToString(),
                MoneyParser.ParseMoney(JsonPathLite.Select(n, "$.prices.salePrice.minPrice")?.ToString()),
                Absolutize(n["image"]?["imgUrl"]?.ToString())));
        }

        return cards; // lista vazia = fim da paginação (o scraper para a keyword)
    }

    /// <summary>Primeira moeda declarada no JSON (<c>"currency"</c>/<c>"currencyCode"</c>); <c>null</c> sem marcador.</summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public string? DetectCurrency(string json)
    {
        var m = CurrencyRegex().Match(json);
        return m.Success ? m.Groups["cur"].Value : null;
    }

    /// <summary>
    /// Parseia o JSON embutido da página de produto. Moeda ≠ BRL →
    /// <see cref="LocaleMismatchException"/>; sem título → <see cref="ParseException"/>.
    /// As variantes emitidas são as do "Enviar de" selecionado (default China); as demais opções
    /// ficam em <c>ShipsFromOptions</c> para o scraper decidir clicar (§4.4).
    /// </summary>
    public SupplierProductDto ParseProduct(string json, string url, DateTimeOffset now)
    {
        JsonNode root;
        try
        {
            root = JsonNode.Parse(json) ?? throw new ParseException(Site, "product", "JSON nulo", Snippet(json));
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ParseException(Site, "product", $"JSON embutido malformado: {ex.Message}", Snippet(json));
        }

        // Fallback SSR devolve o objeto global inteiro (ex.: runParams = { data: {…fields…} })
        if (root is JsonObject o && o["productInfoComponent"] is null
            && o["data"] is JsonObject data && data["productInfoComponent"] is not null)
            root = data;

        var title = First(root, "$.productInfoComponent.subject", "$.titleModule.subject")
            ?? throw new ParseException(Site, "product", "sem título (productInfoComponent.subject)", Snippet(json));
        var (price, currency) = ParsePrice(root)
            ?? throw new ParseException(Site, "product", "sem preço (priceComponent/priceModule)", Snippet(json));
        if (currency != "BRL")
            throw new LocaleMismatchException(currency);

        var props = ParseSkuProperties(root);
        var skus = ParseSkuPrices(JsonPathLite.Select(root, "$.priceComponent.skuPriceList") as JsonArray);
        var shipsFromProp = props.FirstOrDefault(p => ShipsFromNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        var shipsFrom = shipsFromProp is null ? null : DefaultShipsFrom(shipsFromProp);
        var shipsFromOptions = shipsFromProp?.Values.Select(v => v.Name).ToArray() ?? [];

        var variants = BuildVariants(props, skus, shipsFromProp, shipsFrom, out var truncated);

        var shipping = ParseShipping(root, out var deliveryDaysMax);
        var images = (JsonPathLite.Select(root, "$.imageComponent.imagePathList") as JsonArray)?
            .Select(i => Absolutize(i?.ToString()))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];

        var attributes = new JsonObject
        {
            ["source"] = "embedded",
            ["shipsFrom"] = shipsFrom,
            ["shipsFromOptions"] = new JsonArray(shipsFromOptions.Select(v => (JsonNode)v).ToArray()),
            ["deliveryDaysMax"] = deliveryDaysMax,
        };
        if (truncated)
            attributes["skuTruncated"] = true;

        return new SupplierProductDto(
            PlatformCode.AliExpress,
            ExtractItemId(url) ?? First(root, "$.productInfoComponent.id")
                ?? throw new ParseException(Site, "product", $"URL sem id reconhecível: {url}", Snippet(json)),
            url, title, Currency.BRL, price, [new PriceTierDto(1, price)],
            Moq: 1,
            WeightKg: ParseWeight(root),
            ImageUrl: images.FirstOrDefault(),
            Images: images,
            Variants: variants,
            Seller: ParseSeller(root),
            SoldCount: MoneyParser.ParseIntLoose(First(root, "$.tradeComponent.formatTradeCount")),
            ShippingEstimateBrl: shipping,
            InStock: skus.Count == 0 || variants.Count == 0 || variants.Any(v => v.Stock is null or > 0),
            Attributes: attributes,
            CapturedAt: now)
        {
            ShipsFrom = shipsFrom,
            ShipsFromOptions = shipsFromOptions,
        };
    }

    /// <summary>
    /// Aplica o recálculo do mtop (<c>mtop.aliexpress.pdp.pc.query</c>) disparado ao trocar o
    /// "Enviar de": substitui preço, variantes e frete pelo resultado, sem reparsear o DOM.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Contrato de instância: o parser é injetado via DI e ganhará estado na calibração do dia 1")]
    public SupplierProductDto ApplyShipsFromUpdate(SupplierProductDto dto, string mtopJson, string shipsFrom)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(mtopJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ParseException(Site, "product", $"mtop malformado: {ex.Message}", Snippet(mtopJson));
        }

        var result = JsonPathLite.Select(root, "$.data.result") ?? root
            ?? throw new ParseException(Site, "product", "mtop sem data.result", Snippet(mtopJson));

        var priceInfo = ParsePrice(result);
        if (priceInfo is { Currency: not "BRL" })
            throw new LocaleMismatchException(priceInfo.Value.Currency);
        var price = priceInfo?.Value ?? dto.Price;

        var skus = ParseSkuPrices(JsonPathLite.Select(result, "$.priceComponent.skuPriceList") as JsonArray);
        var variants = skus.Count == 0 ? dto.Variants : skus.Select(s => new VariantDto(
            s.SkuId,
            new Dictionary<string, string>(StringComparer.Ordinal) { [ShipsFromNames[0]] = shipsFrom },
            s.Amount, s.Stock, $"{ShipsFromNames[0]}={shipsFrom}", null)).ToList();

        var shipping = ParseShipping(result, out var deliveryDaysMax);

        var attributes = (JsonNode.Parse(dto.Attributes.ToJsonString()) as JsonObject)!;
        attributes["shipsFrom"] = shipsFrom;
        if (deliveryDaysMax is not null)
            attributes["deliveryDaysMax"] = deliveryDaysMax;

        return dto with
        {
            Price = price,
            PriceTiers = [new PriceTierDto(1, price)],
            Variants = variants,
            ShippingEstimateBrl = shipping ?? dto.ShippingEstimateBrl,
            InStock = variants.Count == 0 || variants.Any(v => v.Stock is null or > 0),
            Attributes = attributes,
            ShipsFrom = shipsFrom,
        };
    }

    /// <summary>Id numérico do produto na URL <c>/item/{id}.html</c>; <c>null</c> quando irreconhecível.</summary>
    public static string? ExtractItemId(string url)
    {
        var m = ItemIdRegex().Match(url);
        return m.Success ? m.Groups["id"].Value : null;
    }

    // ---------- privados ----------

    private sealed record SkuProperty(string PropId, string Name, IReadOnlyList<SkuPropertyValue> Values);

    private sealed record SkuPropertyValue(string ValueId, string Name, bool Selected, string? ImageUrl);

    private sealed record SkuPrice(string SkuId, string PropIds, decimal? Amount, int? Stock);

    private static (decimal Value, string Currency)? ParsePrice(JsonNode root)
    {
        var amount = JsonPathLite.Select(root, "$.priceComponent.discountPrice.minActivityAmount")
            ?? JsonPathLite.Select(root, "$.priceModule.minAmount");
        var value = MoneyParser.ParseMoney(amount?["value"]?.ToString());
        return value is null ? null : (value.Value, amount?["currency"]?.ToString() ?? "?");
    }

    private static List<SkuProperty> ParseSkuProperties(JsonNode root)
    {
        var arr = JsonPathLite.Select(root, "$.skuComponent.productSKUPropertyList") as JsonArray;
        var props = new List<SkuProperty>();
        foreach (var p in arr?.OfType<JsonObject>() ?? [])
        {
            var propId = p["skuPropertyId"]?.ToString();
            var name = p["skuPropertyName"]?.ToString();
            if (propId is null || name is null)
                continue;
            var values = (p["skuPropertyValues"] as JsonArray)?.OfType<JsonObject>()
                .Select(v => new SkuPropertyValue(
                    v["propertyValueId"]?.ToString() ?? string.Empty,
                    v["propertyValueName"]?.ToString() ?? string.Empty,
                    v["selected"]?.GetValue<bool>() ?? false,
                    v["skuPropertyImagePath"]?.ToString()))
                .Where(v => v.ValueId.Length > 0 && v.Name.Length > 0)
                .ToList() ?? [];
            props.Add(new SkuProperty(propId, name, values));
        }

        return props;
    }

    private static List<SkuPrice> ParseSkuPrices(JsonArray? skuPriceList)
    {
        var skus = new List<SkuPrice>();
        foreach (var s in skuPriceList?.OfType<JsonObject>() ?? [])
        {
            var skuId = s["skuId"]?.ToString();
            if (string.IsNullOrEmpty(skuId))
                continue;
            skus.Add(new SkuPrice(
                skuId,
                s["skuPropIds"]?.ToString() ?? string.Empty,
                MoneyParser.ParseMoney(JsonPathLite.Select(s, "$.skuVal.skuAmount.value")?.ToString()),
                MoneyParser.ParseIntLoose(JsonPathLite.Select(s, "$.skuVal.availQuantity")?.ToString())));
        }

        return skus;
    }

    private static string DefaultShipsFrom(SkuProperty prop) =>
        (prop.Values.FirstOrDefault(v => v.Selected) ?? prop.Values[0]).Name;

    /// <summary>
    /// Cruza <c>productSKUPropertyList</c> × <c>skuPriceList</c> e mantém só as variantes do
    /// "Enviar de" selecionado (as demais chegam via clique + mtop no scraper). Limite:
    /// <see cref="AliExpressOptions.MaxSkuPerProduct"/>.
    /// </summary>
    private List<VariantDto> BuildVariants(
        List<SkuProperty> props, List<SkuPrice> skus, SkuProperty? shipsFromProp, string? shipsFrom, out bool truncated)
    {
        var variants = new List<VariantDto>();
        foreach (var sku in skus)
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            string? image = null;
            foreach (var pair in sku.PropIds.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split(':');
                if (kv.Length != 2)
                    continue;
                var prop = props.FirstOrDefault(p => p.PropId == kv[0]);
                var value = prop?.Values.FirstOrDefault(v => v.ValueId == kv[1]);
                if (prop is null || value is null)
                    continue;
                options[prop.Name] = value.Name;
                image ??= Absolutize(value.ImageUrl);
            }

            if (shipsFromProp is not null && options.GetValueOrDefault(shipsFromProp.Name) != shipsFrom)
                continue;

            var hint = options.Count > 0 ? string.Join(';', options.Select(o => $"{o.Key}={o.Value}")) : null;
            variants.Add(new VariantDto(sku.SkuId, options, sku.Amount, sku.Stock, hint, image));
        }

        var max = opt.Value.MaxSkuPerProduct;
        truncated = variants.Count > max;
        return truncated ? variants.Take(max).ToList() : variants;
    }

    private static SellerDto? ParseSeller(JsonNode root)
    {
        var storeNum = First(root, "$.sellerComponent.storeNum");
        if (string.IsNullOrEmpty(storeNum))
            return null;
        return new SellerDto(
            storeNum,
            First(root, "$.sellerComponent.storeName"),
            MoneyParser.ParseMoney(First(root, "$.storeComponent.evarageStar")),
            null,
            null);
    }

    private static decimal? ParseShipping(JsonNode root, out int? deliveryDaysMax)
    {
        var biz = JsonPathLite.Select(root, "$.webGeneralFreightCalculateComponent.originalLayoutResultList[0].bizData")
            ?? JsonPathLite.Select(root, "$.shippingModule");
        deliveryDaysMax = MoneyParser.ParseIntLoose(biz?["deliveryDayMax"]?.ToString());
        return MoneyParser.ParseMoney(biz?["displayAmount"]?.ToString());
    }

    private static decimal? ParseWeight(JsonNode root)
    {
        var props = JsonPathLite.Select(root, "$.productPropComponent.props") as JsonArray;
        var weight = props?.OfType<JsonObject>()
            .FirstOrDefault(p => p["attrName"]?.ToString() is "Peso" or "Weight")?["attrValue"]?.ToString();
        return MoneyParser.ParseWeightKg(weight);
    }

    private static string? First(JsonNode root, params string[] paths) =>
        paths.Select(p => JsonPathLite.Select(root, p)?.ToString()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static string? Absolutize(string? url) =>
        string.IsNullOrWhiteSpace(url) ? null
        : url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url
        : url;

    private static string Snippet(string content) => content[..Math.Min(2000, content.Length)];

    [GeneratedRegex(@"""currency(?:Code)?""\s*:\s*""(?<cur>[A-Z]{3})""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CurrencyRegex();

    [GeneratedRegex(@"/item/(?<id>\d+)\.html", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ItemIdRegex();
}

using System.Text.Json.Nodes;
using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.ScraperTests.AliExpress;

/// <summary>
/// Testes offline do parser com fixtures SINTÉTICAS (hipóteses do spec 01-04 — o reconhecimento
/// dia 1 contra o site real está pendente; ver docs/sites/aliexpress.md).
/// </summary>
[Trait("Category", "Parser")]
public sealed class AliExpressParserTests
{
    private const string BaseUrl = "https://pt.aliexpress.com";
    private const string ProductUrl = "https://pt.aliexpress.com/item/1005006123456789.html";

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "aliexpress", name));

    private static AliExpressParser Parser(AliExpressOptions? opt = null) =>
        new(Options.Create(opt ?? new AliExpressOptions()));

    [Fact]
    public void ParseSearch_xhr_devolve_40_ou_mais_cards_com_id_numerico_preco_e_url_item()
    {
        // Critério de aceite 3
        var cards = Parser().ParseSearch(Fixture("search_fone-tws.xhr.json"), "xhr", BaseUrl);

        cards.Should().HaveCountGreaterThanOrEqualTo(40);
        cards.Should().OnlyContain(c => c.ExternalId.All(char.IsAsciiDigit));
        cards.Should().OnlyContain(c => c.Price != null && c.Price > 0);
        cards.Should().OnlyContain(c => c.Url == $"{BaseUrl}/item/{c.ExternalId}.html");
        cards.Should().OnlyContain(c => !string.IsNullOrWhiteSpace(c.Title));
        cards.Select(c => c.ExternalId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ParseSearch_embedded_array_devolve_mesmos_ids_da_xhr()
    {
        var fromXhr = Parser().ParseSearch(Fixture("search_fone-tws.xhr.json"), "xhr", BaseUrl);
        var fromEmbedded = Parser().ParseSearch(Fixture("search_fone-tws.embedded.json"), "embedded", BaseUrl);

        fromEmbedded.Select(c => c.ExternalId).Should().BeEquivalentTo(fromXhr.Select(c => c.ExternalId));
    }

    [Fact]
    public void DetectCurrency_le_a_primeira_moeda_do_json()
    {
        Parser().DetectCurrency(Fixture("search_fone-tws.xhr.json")).Should().Be("BRL");
        Parser().DetectCurrency(Fixture("search_fone-tws_usd.xhr.json")).Should().Be("USD");
        Parser().DetectCurrency(Fixture("product_tws_multi-sku.embedded.json")).Should().Be("BRL");
        Parser().DetectCurrency("{\"foo\":1}").Should().BeNull();
    }

    [Fact]
    public void ParseProduct_multi_sku_extrai_titulo_preco_variantes_shipsfrom_vendedor_e_frete()
    {
        // Critério de aceite 4
        var dto = Parser().ParseProduct(Fixture("product_tws_multi-sku.embedded.json"), ProductUrl, DateTimeOffset.UtcNow);

        dto.Title.Should().Contain("Fone TWS");
        dto.ExternalId.Should().Be("1005006123456789");
        dto.Currency.Should().Be(Currency.BRL);
        dto.Price.Should().Be(89.90m);

        // Variantes do "Enviar de" selecionado (China): 4 cores, Sku = skuId, Options com Cor
        dto.Variants.Should().HaveCountGreaterThanOrEqualTo(4);
        dto.Variants.Should().OnlyContain(v => v.Options.ContainsKey("Cor"));
        dto.Variants.Should().OnlyContain(v => v.Sku.All(char.IsAsciiDigit));
        dto.Variants.Select(v => v.Sku).Should().Contain("12000034567890001");
        dto.Variants.Should().OnlyContain(v => v.Options["Enviar de"] == "China");
        dto.Variants.Single(v => v.Sku == "12000034567890001").Options["Cor"].Should().Be("Preto");
        dto.Variants.Single(v => v.Sku == "12000034567890003").Stock.Should().Be(0);

        dto.ShipsFrom.Should().Be("China");
        dto.ShipsFromOptions.Should().Contain("China").And.Contain("Brasil");

        dto.Seller.Should().NotBeNull();
        dto.Seller!.ExternalId.Should().Be("912345", "seller.ExternalId = sellerComponent.storeNum");
        dto.Seller.Name.Should().Be("TWS Oficial Store");
        dto.Seller.Rating.Should().Be(4.7m);

        dto.SoldCount.Should().Be(1234);
        dto.ShippingEstimateBrl.Should().Be(12.34m);
        dto.WeightKg.Should().Be(0.05m);
        dto.Images.Should().HaveCountGreaterThanOrEqualTo(4).And.OnlyContain(i => i.StartsWith("https://", StringComparison.Ordinal));
        dto.InStock.Should().BeTrue();

        dto.Attributes["deliveryDaysMax"]!.GetValue<int>().Should().Be(38);
        dto.Attributes["shipsFrom"]!.GetValue<string>().Should().Be("China");
        dto.Attributes["source"]!.GetValue<string>().Should().Be("embedded");
    }

    [Theory]
    [InlineData("product_tws_multi-sku.embedded.json")]
    [InlineData("product_capa-simples.embedded.json")]
    public void ParseProduct_todas_as_fixtures_validas_produzem_dto_consistente(string fixture)
    {
        var dto = Parser().ParseProduct(Fixture(fixture), ProductUrl, DateTimeOffset.UtcNow);

        dto.Platform.Should().Be(PlatformCode.AliExpress);
        dto.Title.Should().NotBeNullOrWhiteSpace();
        dto.Currency.Should().Be(Currency.BRL);
        dto.Price.Should().BeGreaterThan(0);
        dto.Moq.Should().Be(1, "AliExpress vende por item (§2.3)");
        dto.PriceTiers.Should().ContainSingle().Which.Price.Should().Be(dto.Price);
        dto.Images.Should().NotBeEmpty();
        dto.SoldCount.Should().BeGreaterThan(0);
        dto.Attributes["source"]!.GetValue<string>().Should().Be("embedded");
    }

    [Fact]
    public void ParseProduct_sem_titulo_lanca_ParseException()
    {
        var act = () => Parser().ParseProduct(Fixture("product_sem-titulo.embedded.json"), ProductUrl, DateTimeOffset.UtcNow);
        act.Should().Throw<ParseException>().WithMessage("*título*");
    }

    [Fact]
    public void ParseProduct_em_moeda_errada_lanca_LocaleMismatch()
    {
        // Cookie de locale não pegou: preços em USD não podem entrar no price_history
        var usd = Fixture("product_tws_multi-sku.embedded.json").Replace("\"BRL\"", "\"USD\"", StringComparison.Ordinal);
        var act = () => Parser().ParseProduct(usd, ProductUrl, DateTimeOffset.UtcNow);
        act.Should().Throw<LocaleMismatchException>().Which.Currency.Should().Be("USD");
    }

    [Fact]
    public void ParseProduct_trunca_variantes_em_MaxSkuPerProduct_e_registra_no_attributes()
    {
        var dto = Parser(new AliExpressOptions { MaxSkuPerProduct = 2 })
            .ParseProduct(Fixture("product_tws_multi-sku.embedded.json"), ProductUrl, DateTimeOffset.UtcNow);

        dto.Variants.Should().HaveCount(2);
        dto.Attributes["skuTruncated"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void ApplyShipsFromUpdate_substitui_preco_variantes_e_frete_pelo_recalculo_mtop()
    {
        // Critério de aceite 5 (metade parser; o clique + interceptação é testado no scraper)
        var parser = Parser();
        var dto = parser.ParseProduct(Fixture("product_tws_multi-sku.embedded.json"), ProductUrl, DateTimeOffset.UtcNow);

        var updated = parser.ApplyShipsFromUpdate(dto, Fixture("mtop_shipsfrom_brasil.json"), "Brasil");

        updated.ShipsFrom.Should().Be("Brasil");
        updated.Price.Should().Be(119.90m);
        updated.PriceTiers.Should().ContainSingle().Which.Price.Should().Be(119.90m);
        updated.Variants.Should().HaveCount(3);
        updated.Variants.Should().OnlyContain(v => v.Options["Enviar de"] == "Brasil");
        updated.ShippingEstimateBrl.Should().Be(0m, "'Enviar de: Brasil' tem frete grátis na fixture");
        updated.Attributes["shipsFrom"]!.GetValue<string>().Should().Be("Brasil");
        updated.Attributes["deliveryDaysMax"]!.GetValue<int>().Should().Be(9);
        updated.ShipsFromOptions.Should().BeEquivalentTo(dto.ShipsFromOptions, "as opções disponíveis não mudam");
    }

    [Fact]
    public void TryFromHtml_extrai_o_runParams_do_html_ssr_e_ParseProduct_aceita_o_wrapper_data()
    {
        // Fallback SSR: regex acha o bloco, o parse é do System.Text.Json
        var emb = EmbeddedJsonExtractor.TryFromHtml(Fixture("product_tws_multi-sku.html"));

        emb.Should().NotBeNull("o HTML SSR tem window.runParams inline");
        emb!.Value.Path.Should().Be("runParams");
        JsonNode.Parse(emb.Value.Json).Should().NotBeNull("o bloco extraído é JSON válido");

        var dto = Parser().ParseProduct(emb.Value.Json, ProductUrl, DateTimeOffset.UtcNow);
        dto.Title.Should().Contain("Fone TWS");
        dto.Variants.Should().HaveCountGreaterThanOrEqualTo(4);
    }

    [Fact]
    public void ExtractItemId_le_o_id_numerico_da_url()
    {
        AliExpressParser.ExtractItemId(ProductUrl).Should().Be("1005006123456789");
        AliExpressParser.ExtractItemId("https://pt.aliexpress.com/w/wholesale-x.html").Should().BeNull();
    }
}

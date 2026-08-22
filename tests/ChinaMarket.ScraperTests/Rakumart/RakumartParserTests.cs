using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Text;
using ChinaMarket.Scraping.Core.Parsing;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Rakumart;

/// <summary>
/// Testes offline do parser com fixtures SINTÉTICAS (hipóteses do spec 01-03 — o reconhecimento
/// dia 1 contra o site real está pendente; ver docs/sites/rakumart.md).
/// </summary>
[Trait("Category", "Parser")]
public sealed class RakumartParserTests
{
    private static readonly SelectorSet Selectors =
        new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get("rakumart");

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rakumart", name));

    private readonly RakumartParser _parser = new();

    [Fact]
    public void ParseSearchDom_devolve_20_ou_mais_cards_com_id_url_e_preco()
    {
        // Critério de aceite 1
        var cards = _parser.ParseSearchDom(Fixture("search_fone-tws_p1.html"), Selectors);

        cards.Should().HaveCountGreaterThanOrEqualTo(20);
        cards.Should().OnlyContain(c => !string.IsNullOrEmpty(c.ExternalId));
        cards.Should().OnlyContain(c => c.Url.StartsWith("https://", StringComparison.Ordinal));
        cards.Should().OnlyContain(c => c.Price != null && c.Price > 0);
        cards.Select(c => c.ExternalId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void ParseSearchJson_devolve_mesmo_conjunto_de_ids_da_fixture_dom()
    {
        // Critério de aceite 2 (tolerância: ordem)
        var fromJson = _parser.ParseSearchJson(Fixture("search_fone-tws.json"), "$.data.result", Selectors.BaseUrl);
        var fromDom = _parser.ParseSearchDom(Fixture("search_fone-tws_p1.html"), Selectors);

        fromJson.Select(c => c.ExternalId).Should().BeEquivalentTo(fromDom.Select(c => c.ExternalId));
        fromJson.Should().OnlyContain(c => c.Url.StartsWith("https://", StringComparison.Ordinal));
        fromJson.Should().OnlyContain(c => c.Price != null && c.Price > 0);
    }

    [Fact]
    public void ParseProduct_com_variacoes_extrai_tudo()
    {
        // Critério de aceite 3
        var dto = _parser.ParseProduct(
            Fixture("product_with-variants.html"), embeddedJson: null,
            "https://www.rakumart.com.br/product/R2001", Selectors, DateTimeOffset.UtcNow);

        dto.Title.Should().Contain("Fone TWS");
        dto.ExternalId.Should().Be("R2001");
        dto.Currency.Should().Be(Currency.CNY);
        dto.PriceTiers.Should().HaveCountGreaterThanOrEqualTo(2);
        dto.Price.Should().Be(12.50m, "o preço é o do menor tier (MOQ)");
        dto.Moq.Should().BeGreaterThanOrEqualTo(1).And.Be(2);
        dto.WeightKg.Should().Be(0.250m);
        dto.Images.Should().HaveCountGreaterThanOrEqualTo(2);
        dto.ImageUrl.Should().StartWith("https://");
        dto.Variants.Should().HaveCountGreaterThanOrEqualTo(3);
        dto.Variants.Should().OnlyContain(v => v.Options.ContainsKey("Cor") && v.Options.ContainsKey("Tamanho"));
        dto.Variants.Should().OnlyContain(v => !string.IsNullOrEmpty(v.SelectorHint));
        dto.Variants.Single(v => v.Sku == "R2001-PT-M").SelectorHint.Should().Be("Cor=Preto;Tamanho=M");
        dto.Seller.Should().NotBeNull();
        dto.Seller!.Name.Should().Be("TWS Factory Store");
        dto.Seller.ExternalId.Should().Be("shop888");
        dto.Seller.Rating.Should().Be(4.8m);
        dto.SoldCount.Should().Be(1234);
        dto.ShippingEstimateBrl.Should().Be(45.00m);
        dto.InStock.Should().BeTrue();
    }

    [Fact]
    public void ParseProduct_so_com_faixas_usa_menor_tier_como_moq_e_preco()
    {
        var dto = _parser.ParseProduct(
            Fixture("product_price-tiers.html"), embeddedJson: null,
            "https://www.rakumart.com.br/product/R3001", Selectors, DateTimeOffset.UtcNow);

        dto.PriceTiers.Should().HaveCount(3);
        dto.Price.Should().Be(9.90m);
        dto.Moq.Should().Be(2, "sem MOQ explícito, vale o MinQty do primeiro tier");
        dto.WeightKg.Should().Be(0.500m, "'500 g' vira 0.500 kg");
        dto.Variants.Should().BeEmpty();
        dto.Seller.Should().BeNull();
    }

    [Fact]
    public void ParseProduct_esgotado_marca_InStock_false()
    {
        // Critério de aceite 4 (metade do parser; o status OutOfStock é testado no upsert)
        var dto = _parser.ParseProduct(
            Fixture("product_out-of-stock.html"), embeddedJson: null,
            "https://www.rakumart.com.br/product/R4001", Selectors, DateTimeOffset.UtcNow);

        dto.InStock.Should().BeFalse();
        dto.Price.Should().Be(3.20m);
        dto.PriceTiers.Should().ContainSingle().Which.MinQty.Should().Be(1);
    }

    [Fact]
    public void ParseProduct_sem_titulo_lanca_ParseException_com_snippet()
    {
        // Critério de aceite 5: ParseException com HtmlSnippet, nunca NullReferenceException
        var html = Fixture("invalid_product_no-title.html");
        var act = () => _parser.ParseProduct(
            html, embeddedJson: null, "https://www.rakumart.com.br/product/R5001", Selectors, DateTimeOffset.UtcNow);

        var ex = act.Should().Throw<ParseException>().Which;
        ex.HtmlSnippet.Should().NotBeNullOrEmpty();
        ex.Message.Should().Contain("title");
    }

    [Fact]
    public void ParseProduct_prefere_estado_embutido_quando_reconhecivel()
    {
        var embedded = Fixture("embedded_product_state.json");
        var dto = _parser.ParseProduct(
            "<html><body>vazio</body></html>", embedded,
            "https://www.rakumart.com.br/product/R6001", Selectors, DateTimeOffset.UtcNow);

        dto.ExternalId.Should().Be("R6001");
        dto.Title.Should().Contain("Smartwatch");
        dto.Price.Should().Be(45.90m);
        dto.PriceTiers.Should().HaveCount(2);
        dto.Moq.Should().Be(2);
        dto.WeightKg.Should().Be(0.120m);
        dto.Variants.Should().HaveCount(2);
        dto.Variants[0].Options.Should().ContainKey("Cor");
        dto.Seller!.ExternalId.Should().Be("shop777");
        dto.Attributes["source"]!.GetValue<string>().Should().Be("embedded");
    }

    [Theory]
    [InlineData("product_with-variants.html")]
    [InlineData("product_price-tiers.html")]
    [InlineData("product_out-of-stock.html")]
    public void Nenhuma_fixture_de_produto_quebra_o_parser(string fixture)
    {
        // Garante que toda fixture product_*.html continua parseável
        var dto = _parser.ParseProduct(
            Fixture(fixture), embeddedJson: null,
            "https://www.rakumart.com.br/product/R9999", Selectors, DateTimeOffset.UtcNow);

        dto.Title.Should().NotBeNullOrWhiteSpace();
        dto.Price.Should().BeGreaterThan(0);
        dto.Moq.Should().BeGreaterThanOrEqualTo(1);
        dto.Images.Should().NotBeEmpty();
    }

    [Fact]
    public void Todas_as_fixtures_product_estao_cobertas_pela_theory()
    {
        // Se alguém adicionar product_*.html sem registrar na Theory acima, este teste acusa
        var fixtures = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "rakumart"), "product_*.html")
            .Select(Path.GetFileName);
        fixtures.Should().BeEquivalentTo("product_with-variants.html", "product_price-tiers.html", "product_out-of-stock.html");
    }

    // Critério de aceite 6 — helpers culturais
    [Theory]
    [InlineData("¥ 12,50", "12.50")]
    [InlineData("R$ 1.234,56", "1234.56")]
    [InlineData("12.5", "12.5")]
    [InlineData("1,234.56", "1234.56")]
    [InlineData("sem preço", null)]
    [InlineData(null, null)]
    public void ParseMoney_interpreta_formatos_culturais(string? input, string? expected)
    {
        var parsed = MoneyParser.ParseMoney(input);
        if (expected is null)
            parsed.Should().BeNull();
        else
            parsed.Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("0,25 kg", "0.250")]
    [InlineData("250 g", "0.250")]
    [InlineData("Peso: 1,5 kg", "1.500")]
    [InlineData("sem peso", null)]
    public void ParseWeightKg_converte_para_kg(string input, string? expected)
    {
        var parsed = MoneyParser.ParseWeightKg(input);
        if (expected is null)
            parsed.Should().BeNull();
        else
            parsed.Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("1.234 vendidos", 1234)]
    [InlineData("Pedido mínimo: 2 peças", 2)]
    [InlineData("nenhum número", null)]
    public void ParseIntLoose_extrai_o_primeiro_inteiro(string input, int? expected) =>
        MoneyParser.ParseIntLoose(input).Should().Be(expected);

    [Fact]
    public void TitleNormalizerLite_baixa_caixa_e_remove_acentos() =>
        TitleNormalizerLite.Normalize("  Fone   TWS  Preto — 2ª Geração ").Should().Be("fone tws preto — 2a geracao");
}

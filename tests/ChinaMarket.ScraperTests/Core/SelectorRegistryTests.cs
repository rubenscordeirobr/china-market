using ChinaMarket.Scraping.Core.Selectors;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Trait("Category", "ScrapingCore")]
public sealed class SelectorRegistryTests
{
    private static string RealDir => Path.Combine(AppContext.BaseDirectory, "Selectors");

    private static string WriteTempSet(string json)
    {
        var dir = Directory.CreateTempSubdirectory("chinamarket-selectors-").FullName;
        File.WriteAllText(Path.Combine(dir, "badsite.selectors.json"), json);
        return dir;
    }

    [Fact]
    public void Carrega_os_jsons_reais_copiados_para_o_output()
    {
        // Garante que os JSONs commitados são válidos e viajam com o binário (bin/.../Selectors/)
        var registry = new SelectorRegistry(RealDir);

        registry.Sites.Should().Contain("rakumart").And.Contain("aliexpress");

        var rakumart = registry.Get("rakumart");
        rakumart.BaseUrl.Should().StartWith("https://");
        rakumart.Pages["search"].Url.Should().Contain("{keyword}");
        rakumart.Get("search", "resultCard").Css.Should().NotBeNullOrWhiteSpace();
        rakumart.Get("search", "nextPage").Role.Should().Be("link");

        var aliexpress = registry.Get("aliexpress");
        aliexpress.Pages["search"].Intercept.Should().NotBeNull("preferimos interceptar XHR/JSON a parsear DOM");
    }

    [Fact]
    public void Get_site_inexistente_lanca_KeyNotFound()
    {
        var registry = new SelectorRegistry(RealDir);
        var act = () => registry.Get("inexistente");
        act.Should().Throw<KeyNotFoundException>().WithMessage("*inexistente*");
    }

    [Fact]
    public void Get_seletor_inexistente_lanca_KeyNotFound_com_site_page_key()
    {
        var registry = new SelectorRegistry(RealDir);
        var act = () => registry.Get("rakumart").Get("search", "naoExiste");
        act.Should().Throw<KeyNotFoundException>().WithMessage("*rakumart.search.naoExiste*");
    }

    [Fact]
    public void SelectorDef_sem_css_role_text_lanca_InvalidDataException_apontando_site_page_key()
    {
        // Critério de aceite 6
        var dir = WriteTempSet("""
            {
              "site": "badsite",
              "version": "1",
              "baseUrl": "https://badsite.test",
              "pages": {
                "search": {
                  "url": "/s?q={keyword}",
                  "selectors": { "cardLink": { "attr": "href" } }
                }
              }
            }
            """);

        var act = () => new SelectorRegistry(dir);
        act.Should().Throw<InvalidDataException>().WithMessage("*badsite.search.cardLink*");
    }

    [Fact]
    public void Pagina_search_sem_keyword_na_url_lanca_InvalidDataException()
    {
        var dir = WriteTempSet("""
            {
              "site": "badsite",
              "version": "1",
              "baseUrl": "https://badsite.test",
              "pages": {
                "search": {
                  "url": "/s?q=fixo",
                  "selectors": { "resultCard": { "css": ".card" } }
                }
              }
            }
            """);

        var act = () => new SelectorRegistry(dir);
        act.Should().Throw<InvalidDataException>().WithMessage("*badsite.search*{keyword}*");
    }

    [Fact]
    public void Json_malformado_lanca_InvalidDataException()
    {
        var dir = WriteTempSet("{ isso não é json válido ");
        var act = () => new SelectorRegistry(dir);
        act.Should().Throw<InvalidDataException>();
    }
}

using ChinaMarket.Scraping.Core.Selectors;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Smoke;

/// <summary>Testa o gerador do relatório de drift com contagens fake (roda offline, sem browser).</summary>
[Trait("Category", "ScrapingCore")]
public sealed class SelectorDriftReportTests
{
    [Fact]
    public async Task Gera_markdown_com_tabela_status_e_lista_missing()
    {
        var report = new SelectorDriftReport("rakumart", "2026-08-21.1", "https://www.rakumart.com.br/search?keyword=x");
        report.Add("resultCard", new SelectorDef(Css: ".goods-item"), 20);
        report.Add("cardTitle", new SelectorDef(Css: ".title"), 0);                       // required ausente → MISSING
        report.Add("nextPage", new SelectorDef(Role: "link", Name: "Próxima", Required: false), 0);

        report.Missing.Should().ContainSingle().Which.Should().Be("cardTitle");

        var md = report.ToMarkdown();
        md.Should().Contain("| key | css/role | count | status |")
            .And.Contain("| resultCard | `.goods-item` | 20 | OK |")
            .And.Contain("| cardTitle | `.title` | 0 | **MISSING** |")
            .And.Contain("| nextPage | `role=link[name=Próxima]` | 0 | ausente (opcional) |")
            .And.Contain("v2026-08-21.1");

        var path = Path.Combine(Path.GetTempPath(), "chinamarket-tests", Guid.NewGuid().ToString("N"), "drift-rakumart-search.md");
        await report.WriteAsync(path);
        File.Exists(path).Should().BeTrue();

        report.Screenshot = [1, 2, 3];
        await report.WriteAsync(path);
        File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "drift-rakumart.png")).Should().BeTrue();
        report.ToMarkdown().Should().Contain("![screenshot](drift-rakumart.png)");
    }

    [Fact]
    public void Sem_required_ausente_Missing_e_vazio()
    {
        var report = new SelectorDriftReport("aliexpress", "2026-08-21.1", "https://pt.aliexpress.com");
        report.Add("resultCard", new SelectorDef(Css: ".card"), 48);
        report.Missing.Should().BeEmpty();
    }
}

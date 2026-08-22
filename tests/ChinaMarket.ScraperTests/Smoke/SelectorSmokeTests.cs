using ChinaMarket.ScraperTests.Infrastructure;
using ChinaMarket.Scraping.Core.Selectors;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Smoke;

/// <summary>
/// Smoke gated (spec 01-07, tarefa 6): abre a página REAL e conta os seletores <c>required</c> do
/// JSON versionado; gera <c>test-results/drift-{site}-{page}.md</c> com screenshot. Sem
/// <c>SCRAPER_SMOKE=1</c> os testes aparecem como SKIPPED (critério 5) — nunca Passed.
/// </summary>
[Collection(BrowserCollection.Name)]
[Trait("Category", "Smoke")]
public sealed class SelectorSmokeTests(HarReplayFixture browsers)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("SCRAPER_SMOKE") == "1";

    [SkippableTheory]
    [InlineData("rakumart", "search", "fone tws")]
    [InlineData("rakumart", "product", null)]
    [InlineData("aliexpress", "search", "fone tws")]
    [InlineData("aliexpress", "product", null)]
    public async Task Seletores_required_encontram_elementos(string site, string pageKey, string? keyword)
    {
        Skip.IfNot(Enabled, "SCRAPER_SMOKE != 1 (smoke abre o site real; roda no cron diário)");

        var set = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get(site);
        var (page, url) = await SmokeNavigator.OpenAsync(browsers.Browsers, set, pageKey, keyword);
        try
        {
            var report = new SelectorDriftReport(site, set.Version, url);
            foreach (var (key, def) in set.Pages[pageKey].Selectors.Where(kv => kv.Value.Required))
                report.Add(key, def, await page.Locate(def).CountAsync());

            report.Screenshot = await page.ScreenshotAsync(new() { FullPage = false });
            await report.WriteAsync(Path.Combine("test-results", $"drift-{site}-{pageKey}.md"));

            report.Missing.Should().BeEmpty(
                $"seletores quebrados em {site}/{pageKey} (v{set.Version}): {string.Join(", ", report.Missing)} — " +
                "ajustar o JSON, incrementar version e regravar fixtures");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }
}

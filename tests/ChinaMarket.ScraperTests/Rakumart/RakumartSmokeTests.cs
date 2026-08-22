using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Xunit;

namespace ChinaMarket.ScraperTests.Rakumart;

/// <summary>
/// Smoke test com página REAL (critério de aceite 10) — só roda com <c>SCRAPER_SMOKE=1</c>
/// (na fase 06 passa a rodar 1× ao dia no Hangfire). Enquanto o reconhecimento do dia 1
/// não acontecer, este teste também serve de sonda dos seletores-HIPÓTESE.
/// </summary>
[Trait("Category", "Smoke")]
public sealed class RakumartSmokeTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("SCRAPER_SMOKE") == "1";

    private sealed class NoopThrottle : IDomainThrottle
    {
        public Task WaitAsync(string domain, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule) => Task.FromResult(true);
    }

    [SkippableFact]
    public async Task Busca_real_fone_tws_encontra_cards_e_parseia_1_produto()
    {
        // Gated (01-07, critério 5): sem a env o teste aparece como Skipped — nunca Passed
        Skip.IfNot(Enabled, "SCRAPER_SMOKE != 1 (abre o site real)");

        var selectors = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get("rakumart");
        var parser = new RakumartParser();

        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Locale = "pt-BR" });
        var page = await context.NewPageAsync();

        var searchUrl = selectors.BaseUrl + selectors.Pages["search"].Url
            .Replace("{keyword}", Uri.EscapeDataString("fone tws"), StringComparison.Ordinal)
            .Replace("{page}", "1", StringComparison.Ordinal);
        await page.GotoAsync(selectors.BaseUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await HumanDelay.RandomAsync(1500, 4000, CancellationToken.None);
        await page.GotoAsync(searchUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 3);

        var cards = parser.ParseSearchDom(await page.ContentAsync(), selectors);
        cards.Should().NotBeEmpty("a busca real por 'fone tws' deve devolver ≥ 1 card");

        await HumanDelay.RandomAsync(1500, 4000, CancellationToken.None);
        await page.GotoAsync(cards[0].Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        var embedded = await page.EvaluateAsync<string?>(
            "() => { const s = window.__NUXT__ ?? window.__INITIAL_STATE__; return s ? JSON.stringify(s) : null; }");
        var dto = parser.ParseProduct(
            await page.ContentAsync(), embedded, cards[0].Url, selectors, DateTimeOffset.UtcNow);

        dto.Title.Should().NotBeNullOrWhiteSpace();
        dto.Price.Should().BeGreaterThan(0);
    }
}

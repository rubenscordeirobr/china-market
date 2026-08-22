using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Xunit;

namespace ChinaMarket.ScraperTests.AliExpress;

/// <summary>
/// Smoke test com página REAL (critério de aceite 9) — só roda com <c>SCRAPER_SMOKE=1</c> e proxy
/// BR configurado no ambiente. Enquanto o reconhecimento do dia 1 não acontecer, este teste é a
/// sonda das HIPÓTESES (nome do objeto global, endpoint XHR, formato do <c>aep_usuc_f</c>) —
/// ver docs/sites/aliexpress.md.
/// </summary>
[Trait("Category", "Smoke")]
public sealed class AliExpressSmokeTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("SCRAPER_SMOKE") == "1";

    [SkippableFact]
    public async Task Busca_real_fone_tws_retorna_cards_em_BRL_e_1_produto_parseado()
    {
        // Gated (01-07, critério 5): sem a env o teste aparece como Skipped — nunca Passed
        Skip.IfNot(Enabled, "SCRAPER_SMOKE != 1 (abre o site real)");

        var selectors = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get("aliexpress");
        var parser = new AliExpressParser(Options.Create(new AliExpressOptions()));

        using var pw = await Playwright.CreateAsync();
        await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Locale = "pt-BR" });
        await AliExpressLocale.EnsureAsync(context, CancellationToken.None);

        var page = await context.NewPageAsync();
        await page.RouteAsync("**/*.{png,jpg,jpeg,webp,gif,woff,woff2,mp4}", r => r.AbortAsync());

        var searchDef = selectors.Pages["search"];
        var searchUrl = selectors.BaseUrl + searchDef.Url
            .Replace("{keywordSlug}", "fone-tws", StringComparison.Ordinal)
            .Replace("{page}", "1", StringComparison.Ordinal);
        var xhrRegex = UrlGlobMatcher.ToRegex(searchDef.Intercept!.UrlGlob);
        var xhr = page.WaitForResponseAsync(r => xhrRegex.IsMatch(r.Url) && r.Ok, new() { Timeout = 20_000 });

        await page.GotoAsync(searchUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 4);

        string json;
        string source;
        try
        {
            json = await (await xhr).TextAsync();
            source = "xhr";
        }
        catch (TimeoutException)
        {
            var emb = await EmbeddedJsonExtractor.TryAsync(page, searchDef.Embedded!.Globals);
            emb.Should().NotBeNull("sem XHR nem JSON embutido — anotar o novo objeto global em docs/sites/aliexpress.md");
            (json, source) = emb!.Value;
        }

        parser.DetectCurrency(json).Should().Be("BRL", "o cookie aep_usuc_f precisa fixar a moeda");
        var cards = parser.ParseSearch(json, source, selectors.BaseUrl);
        cards.Should().NotBeEmpty("a busca real por 'fone tws' deve devolver ≥ 1 card");

        await HumanDelay.RandomAsync(1500, 4000, CancellationToken.None);
        await page.GotoAsync(cards[0].Url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        var product = await EmbeddedJsonExtractor.TryAsync(page, selectors.Pages["product"].Embedded!.Globals);
        product.Should().NotBeNull("o JSON embutido do produto deve existir (validar globals no dia 1)");

        var dto = parser.ParseProduct(product!.Value.Json, cards[0].Url, DateTimeOffset.UtcNow);
        dto.Title.Should().NotBeNullOrWhiteSpace();
        dto.Price.Should().BeGreaterThan(0);
    }
}

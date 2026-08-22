using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Selectors;
using Microsoft.Playwright;

namespace ChinaMarket.ScraperTests.Smoke;

/// <summary>
/// Navegação dos smoke tests (spec 01-07): abre a página REAL do site pedida usando os templates de
/// URL do <c>{site}.selectors.json</c>. Para <c>product</c> (sem id conhecido), abre a busca e segue
/// o primeiro <c>cardLink</c>. Só é usado sob <c>SCRAPER_SMOKE=1</c>; a fase 06 reutiliza no Hangfire.
/// </summary>
public static class SmokeNavigator
{
    /// <summary>Abre a página <paramref name="pageKey"/> do site e devolve (página, URL efetiva).</summary>
    public static async Task<(IPage Page, string Url)> OpenAsync(
        IBrowserProvider browsers, SelectorSet set, string pageKey, string? keyword,
        CancellationToken ct = default)
    {
        var context = await browsers.NewContextAsync(BrowserLaunchProfile.Headless,
            new() { Locale = "pt-BR", TimezoneId = "America/Sao_Paulo" }, ct);
        var page = await context.NewPageAsync();

        // Aquecimento como humano: home primeiro, com delay (§5.1 C2)
        await page.GotoAsync(set.BaseUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        await HumanDelay.RandomAsync(1_500, 4_000, ct);

        var url = pageKey switch
        {
            "home" => set.BaseUrl,
            "search" => SearchUrl(set, keyword ?? "fone tws"),
            "product" => await FirstProductUrlAsync(page, set, keyword ?? "fone tws", ct),
            _ => throw new ArgumentOutOfRangeException(nameof(pageKey), pageKey, "página desconhecida no smoke"),
        };

        await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 3, ct);
        return (page, url);
    }

    private static string SearchUrl(SelectorSet set, string keyword) =>
        set.BaseUrl + set.Pages["search"].Url
            .Replace("{keyword}", Uri.EscapeDataString(keyword), StringComparison.Ordinal)
            .Replace("{keywordSlug}", keyword.Trim().Replace(' ', '-'), StringComparison.Ordinal)
            .Replace("{page}", "1", StringComparison.Ordinal);

    private static async Task<string> FirstProductUrlAsync(IPage page, SelectorSet set, string keyword, CancellationToken ct)
    {
        await page.GotoAsync(SearchUrl(set, keyword), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        await HumanDelay.RandomAsync(1_000, 2_500, ct);

        var linkDef = set.Get("search", "cardLink");
        var href = await page.Locate(linkDef).First.GetAttributeAsync(linkDef.Attr ?? "href")
            ?? throw new InvalidOperationException($"cardLink sem href em {set.Site} — drift na busca?");
        return href.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? href
            : new Uri(new Uri(set.BaseUrl), href).ToString();
    }
}

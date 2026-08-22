using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.Rakumart;

/// <summary>
/// Scraper do Rakumart: navegação orgânica (home → busca → produto, §5.1 C4), interceptação de
/// JSON com fallback DOM (§9), paginação até <c>MaxPagesPerKeyword</c> e limites do run.
/// Toda navegação passa pelo <see cref="PageVisit"/> (throttle + delay humano + BlockDetector);
/// <see cref="BlockedException"/> sobe (o run vira Blocked no 01-05), <see cref="ParseException"/>
/// conta em <c>items_failed</c> e grava artefatos (html + screenshot) no TraceDir.
/// </summary>
public sealed class RakumartScraper(
    SelectorRegistry selectors,
    PageVisit visit,
    ScrapeResiliencePipelines pipelines,
    RakumartParser parser,
    IOptions<RakumartOptions> opt,
    IOptions<BrowserOptions> browserOpt,
    ChinaMarketMetrics metrics,
    ILogger<RakumartScraper> log) : IRakumartScraper
{
    /// <inheritdoc />
    public PlatformCode Platform => PlatformCode.Rakumart;

    private SelectorSet S => selectors.Get("rakumart");

    /// <inheritdoc />
    public async IAsyncEnumerable<SupplierProductDto> ScrapeAsync(
        ScrapeContext ctx, [EnumeratorCancellation] CancellationToken ct)
    {
        var page = await ctx.Browser.NewPageAsync();
        try
        {
            var host = new Uri(S.BaseUrl).Host;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var emitted = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ctx.Limits.EffectiveMaxDuration);
            var t = deadline.Token;

            // Navegação orgânica: home uma vez por run (§5.1 C4)
            await pipelines.For(host).ExecuteAsync(
                async k => await visit.GotoAsync(ctx, page, S.BaseUrl, new("Rakumart", "home"), k), t);
            await TryClickAsync(page, S.Get("home", "cookieAccept"));

            foreach (var keyword in ctx.Keywords)
            {
                for (var p = 1; p <= ctx.Limits.MaxPagesPerKeyword; p++)
                {
                    var listing = await LoadSearchPageAsync(ctx, page, keyword, p, t);
                    if (listing.Count == 0)
                        break;
                    var hasNext = await page.Locate(S.Get("search", "nextPage")).CountAsync() > 0;

                    foreach (var card in listing)
                    {
                        if (!seen.Add(card.ExternalId))
                            continue;
                        if (emitted >= ctx.Limits.MaxItemsPerRun)
                            yield break;

                        SupplierProductDto? dto = null;
                        try
                        {
                            dto = await pipelines.For(host).ExecuteAsync(
                                async k => await ScrapeProductAsync(ctx, page, card, k), t);
                            await ctx.Progress.ItemFoundAsync(t);
                            emitted++;
                            metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "success"));
                        }
                        catch (BlockedException ex)
                        {
                            // Sobe: o run vira Blocked e a sessão é liberada como Blocked (01-05)
                            await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, t);
                            metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "blocked"));
                            throw;
                        }
                        catch (ParseException ex)
                        {
                            await ctx.Progress.ItemFailedAsync(ex.Message, t);
                            metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "failed"));
                            await SaveFailureArtifactsAsync(page, ctx.ScrapeRunId, card.ExternalId, ex);
                        }

                        if (dto is not null)
                            yield return dto;
                    }

                    if (!hasNext)
                        break;
                }
            }
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    private async Task<IReadOnlyList<ListingCard>> LoadSearchPageAsync(
        ScrapeContext ctx, IPage page, string keyword, int pageNo, CancellationToken ct)
    {
        var def = S.Pages["search"];
        var url = S.BaseUrl + def.Url
            .Replace("{keyword}", Uri.EscapeDataString(keyword), StringComparison.Ordinal)
            .Replace("{page}", pageNo.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        // Interceptação: registrada ANTES de navegar — se o site usar XHR de busca, pegamos o JSON cru (§9)
        Task<IResponse>? jsonTask = null;
        if (def.Intercept is { } intercept)
        {
            var urlRegex = new Regex(GlobToRegex(intercept.UrlGlob), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            jsonTask = page.WaitForResponseAsync(
                r => urlRegex.IsMatch(r.Url) && r.Status == 200, new() { Timeout = 15_000 });
        }

        await visit.GotoAsync(ctx, page, url, new("Rakumart", "search"), ct);
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 4, ct); // dispara lazy-load de cards

        if (jsonTask is not null)
        {
            try
            {
                var resp = await jsonTask;
                return parser.ParseSearchJson(await resp.TextAsync(), def.Intercept!.JsonPath, S.BaseUrl);
            }
            catch (TimeoutException)
            {
                if (log.IsEnabled(LogLevel.Debug))
                    log.LogDebug("Sem XHR de busca para '{Keyword}' (p{Page}), usando DOM", keyword, pageNo);
            }
        }

        return parser.ParseSearchDom(await page.ContentAsync(), S);
    }

    private async Task<SupplierProductDto> ScrapeProductAsync(
        ScrapeContext ctx, IPage page, ListingCard card, CancellationToken ct)
    {
        await HumanBehavior.MoveMouseAsync(page, ct);
        await visit.GotoAsync(ctx, page, card.Url, new("Rakumart", "product"), ct);
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 3, ct);

        // Estado embutido (__NUXT__/__INITIAL_STATE__) é preferido ao DOM quando reconhecível
        var embedded = await page.EvaluateAsync<string?>(
            "() => { const s = window.__NUXT__ ?? window.__INITIAL_STATE__; return s ? JSON.stringify(s) : null; }");
        var html = await page.ContentAsync();
        var dto = parser.ParseProduct(html, embedded, card.Url, S, DateTimeOffset.UtcNow, opt.Value.DefaultCurrency);

        // Variações que só carregam ao clicar (preço/estoque por SKU): 1 clique por opção, limitado
        if (dto.Variants.Count == 0
            && await page.Locate(S.Get("product", "skuOption")).CountAsync() is > 0 and var optionCount
            && optionCount <= opt.Value.MaxSkuClicks)
        {
            dto = dto with { Variants = await parser.ExpandVariantsByClickAsync(page, S, opt.Value.MaxSkuClicks, ct) };
        }

        return dto;
    }

    /// <summary>Clica em um elemento opcional (ex.: banner de cookies) sem falhar quando ausente.</summary>
    private static async Task TryClickAsync(IPage page, SelectorDef def)
    {
        try
        {
            var locator = page.Locate(def).First;
            if (await locator.IsVisibleAsync())
                await locator.ClickAsync(new() { Timeout = 2_000 });
        }
        catch (PlaywrightException)
        {
            // opcional: ausência não é erro
        }
        catch (TimeoutException)
        {
            // opcional: ausência não é erro
        }
    }

    /// <summary>Grava html + screenshot em <c>TraceDir/{runId}/</c> para diagnóstico de ParseException.</summary>
    private async Task SaveFailureArtifactsAsync(IPage page, long runId, string externalId, ParseException ex)
    {
        try
        {
            var dir = Path.Combine(browserOpt.Value.TraceDir, runId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            var safeId = string.Concat(externalId.Where(char.IsLetterOrDigit));
            await File.WriteAllTextAsync(Path.Combine(dir, $"{safeId}.html"), await page.ContentAsync());
            await page.ScreenshotAsync(new() { Path = Path.Combine(dir, $"{safeId}.png"), FullPage = false });
            log.LogWarning(ex, "ParseException em {ExternalId}; artefatos em {Dir}", externalId, dir);
        }
        catch (Exception artifactEx) when (artifactEx is IOException or PlaywrightException or TimeoutException)
        {
            log.LogWarning(artifactEx, "Falha ao gravar artefatos de {ExternalId}", externalId);
        }
    }

    /// <summary>Converte o glob do JSON de seletores (<c>**/api/**</c>) em regex.</summary>
    internal static string GlobToRegex(string glob) =>
        "^" + Regex.Escape(glob)
            .Replace(@"\*\*", "§§", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace("§§", ".*", StringComparison.Ordinal) + "$";
}

using System.Globalization;
using System.Runtime.CompilerServices;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>
/// Scraper do AliExpress (§5.2/§4.4): cookie de locale BRL fixado <b>antes</b> da primeira
/// navegação; busca via XHR <c>/fn/search-pc/index</c> com fallback no JSON embutido; produto via
/// JSON embutido; "Enviar de" preferido via clique + interceptação do mtop; slider CAPTCHA tratado
/// pelo <see cref="SliderCaptchaHandler"/>; recursos estáticos abortados via <c>RouteAsync</c>
/// (páginas de 3–6 MB caem para ~400 KB — custo de proxy residencial, §5.3).
/// </summary>
public sealed class AliExpressScraper(
    SelectorRegistry selectors,
    PageVisit visit,
    ScrapeResiliencePipelines pipelines,
    AliExpressParser parser,
    SliderCaptchaHandler captcha,
    IOptions<AliExpressOptions> opt,
    ChinaMarketMetrics metrics,
    ILogger<AliExpressScraper> log) : IAliExpressScraper
{
    private const string StaticResourceGlob = "**/*.{png,jpg,jpeg,webp,gif,woff,woff2,mp4}";

    /// <inheritdoc />
    public PlatformCode Platform => PlatformCode.AliExpress;

    private SelectorSet S => selectors.Get("aliexpress");

    /// <inheritdoc />
    public async IAsyncEnumerable<SupplierProductDto> ScrapeAsync(
        ScrapeContext ctx, [EnumeratorCancellation] CancellationToken ct)
    {
        // Locale ANTES de qualquer navegação — sem isso o preço vem em USD/CNY conforme o IP
        await AliExpressLocale.EnsureAsync(ctx.Browser, ct);

        var page = await ctx.Browser.NewPageAsync();
        try
        {
            await page.RouteAsync(StaticResourceGlob, r => r.AbortAsync());

            var host = new Uri(S.BaseUrl).Host;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var emitted = 0;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ctx.Limits.EffectiveMaxDuration);
            var t = deadline.Token;

            foreach (var keyword in ctx.Keywords)
            {
                for (var p = 1; p <= ctx.Limits.MaxPagesPerKeyword; p++)
                {
                    IReadOnlyList<ListingCard> cards;
                    try
                    {
                        cards = await pipelines.For(host).ExecuteAsync(
                            async k => await LoadSearchAsync(ctx, page, keyword, p, k), t);
                    }
                    catch (BlockedException ex)
                    {
                        await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, t);
                        metrics.ScrapePages.Add(1, new("platform", "AliExpress"), new("outcome", "blocked"));
                        throw;
                    }

                    if (cards.Count == 0)
                        break;

                    foreach (var card in cards)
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
                            metrics.ScrapePages.Add(1, new("platform", "AliExpress"), new("outcome", "success"));
                        }
                        catch (BlockedException ex) when (ex.Signal == BlockSignal.Captcha)
                        {
                            metrics.ScrapePages.Add(1, new("platform", "AliExpress"), new("outcome", "blocked"));
                            var solved = await TryResolveCaptchaAsync(page, ctx, t);
                            if (!solved)
                            {
                                await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, t);
                                throw;
                            }

                            // Resolvido: o item volta no próximo run; não insistimos na mesma sessão
                            continue;
                        }
                        catch (BlockedException ex)
                        {
                            await ctx.Progress.BlockDetectedAsync(ex.Signal, ex.Url, t);
                            metrics.ScrapePages.Add(1, new("platform", "AliExpress"), new("outcome", "blocked"));
                            throw;
                        }
                        catch (ParseException ex)
                        {
                            await ctx.Progress.ItemFailedAsync(ex.Message, t);
                            metrics.ScrapePages.Add(1, new("platform", "AliExpress"), new("outcome", "failed"));
                        }

                        if (dto is not null)
                            yield return dto;
                    }
                }
            }
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>
    /// Busca: registra a interceptação da XHR <b>antes</b> de navegar; sem XHR em tempo hábil, cai
    /// para o JSON embutido. Moeda ≠ BRL → <see cref="LocaleMismatchException"/> antes de emitir
    /// qualquer item (critério 2).
    /// </summary>
    private async Task<IReadOnlyList<ListingCard>> LoadSearchAsync(
        ScrapeContext ctx, IPage page, string keyword, int pageNo, CancellationToken ct)
    {
        var def = S.Pages["search"];
        var slug = keyword.Trim().ToLowerInvariant().Replace(' ', '-');
        var url = S.BaseUrl + def.Url
            .Replace("{keywordSlug}", slug, StringComparison.Ordinal)
            .Replace("{keyword}", Uri.EscapeDataString(keyword), StringComparison.Ordinal)
            .Replace("{page}", pageNo.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        Task<IResponse>? xhr = null;
        if (def.Intercept is { } intercept)
        {
            var urlRegex = UrlGlobMatcher.ToRegex(intercept.UrlGlob);
            xhr = page.WaitForResponseAsync(r => urlRegex.IsMatch(r.Url) && r.Ok, new() { Timeout = 12_000 });
        }

        await visit.GotoAsync(ctx, page, url, new("AliExpress", "search"), ct);
        await TryClickAsync(page, S.Get("search", "closeCouponPopup"));   // §4.4 pop-ups de cupom
        await HumanBehavior.ScrollLikeHumanAsync(page, steps: 5, ct);     // itemList carrega por scroll

        string json;
        string source;
        try
        {
            if (xhr is null)
                throw new TimeoutException("sem intercept configurado");
            json = await (await xhr).TextAsync();
            source = "xhr";
        }
        catch (TimeoutException)
        {
            var emb = await EmbeddedJsonExtractor.TryAsync(page, def.Embedded?.Globals ?? [])
                ?? throw new ParseException("aliexpress", "search",
                    "sem XHR nem JSON embutido — mudou o nome do objeto global?", await SnippetAsync(page));
            (json, source) = emb;
        }

        if (parser.DetectCurrency(json) is { } cur && cur != "BRL")
            throw new LocaleMismatchException(cur);
        return parser.ParseSearch(json, source, S.BaseUrl);
    }

    /// <summary>
    /// Produto: JSON embutido preferido ao DOM (§9). Se o "Enviar de" preferido existir e não for o
    /// selecionado, clica (por texto — §4.4) e intercepta o recálculo mtop em vez de reparsear DOM.
    /// </summary>
    private async Task<SupplierProductDto> ScrapeProductAsync(
        ScrapeContext ctx, IPage page, ListingCard card, CancellationToken ct)
    {
        await HumanBehavior.MoveMouseAsync(page, ct);
        await visit.GotoAsync(ctx, page, card.Url, new("AliExpress", "product"), ct);

        var def = S.Pages["product"];
        var emb = await EmbeddedJsonExtractor.TryAsync(page, def.Embedded?.Globals ?? [])
            ?? throw new ParseException("aliexpress", "product", "JSON embutido ausente", await SnippetAsync(page));
        var dto = parser.ParseProduct(emb.Json, card.Url, DateTimeOffset.UtcNow);

        // "Enviar de": China = preço base comparável; Brasil = sem imposto de importação (§2.3)
        if (opt.Value.PreferredShipsFrom is { Length: > 0 } pref
            && dto.ShipsFromOptions.Contains(pref, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(dto.ShipsFrom, pref, StringComparison.OrdinalIgnoreCase)
            && def.Intercept is { } intercept)
        {
            var urlRegex = UrlGlobMatcher.ToRegex(intercept.UrlGlob);
            var recalc = page.WaitForResponseAsync(r => urlRegex.IsMatch(r.Url) && r.Ok, new() { Timeout = 10_000 });
            await page.GetByText(pref, new() { Exact = true }).First.ClickAsync();
            await HumanDelay.RandomAsync(800, 2000, ct);
            try
            {
                dto = parser.ApplyShipsFromUpdate(dto, await (await recalc).TextAsync(), pref);
            }
            catch (TimeoutException)
            {
                if (log.IsEnabled(LogLevel.Debug))
                    log.LogDebug("Sem recálculo mtop para ships-from em {Url}; mantendo {From}", card.Url, dto.ShipsFrom);
            }
        }

        return dto;
    }

    /// <summary>Handler de CAPTCHA com orçamento total <see cref="AliExpressOptions.CaptchaHumanTimeout"/>.</summary>
    private async Task<bool> TryResolveCaptchaAsync(IPage page, ScrapeContext ctx, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(opt.Value.CaptchaHumanTimeout);
        try
        {
            return await captcha.TryResolveAsync(page, ctx, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // orçamento do desafio esgotado; o cancelamento do run continua propagando
        }
    }

    /// <summary>Clica em um elemento opcional (pop-up de cupom etc.) sem falhar quando ausente.</summary>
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

    private static async Task<string> SnippetAsync(IPage page)
    {
        var html = await page.ContentAsync();
        return html[..Math.Min(2000, html.Length)];
    }
}

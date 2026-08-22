using System.Diagnostics;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Resilience;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>
/// O <b>único</b> caminho permitido para navegar: garante throttle por domínio (§5.1 C1),
/// delay humano (§5.1 C2) e inspeção de bloqueio (§5.1 D4) em toda navegação.
/// </summary>
public sealed class PageVisit(IDomainThrottle throttle, BlockDetector detector, ChinaMarketMetrics metrics)
{
    /// <summary>
    /// Overload usado pelos scrapers dentro de um run (spec 01-05): cobra o
    /// <see cref="ScrapeContext.Budget"/> (contador da sessão + quota diária, §5.1 C3) <b>antes</b>
    /// de navegar e delega para <see cref="GotoAsync(IPage, string, PageVisitOptions?, CancellationToken)"/>.
    /// </summary>
    public async Task<IResponse?> GotoAsync(ScrapeContext ctx, IPage page, string url, PageVisitOptions? options, CancellationToken ct)
    {
        if (ctx.Budget is { } budget)
            await budget.CountPageAsync(ct);
        return await GotoAsync(page, url, options, ct);
    }

    /// <summary>
    /// Navega para <paramref name="url"/> respeitando throttle + delay e inspecionando a resposta.
    /// Lança <see cref="BlockedException"/> em <c>HardBlock</c>/<c>Captcha</c>/<c>LoginRedirect</c>;
    /// <c>SuspiciousEmpty</c> <b>não</b> lança — o scraper decide (tenta o parse; se falhar,
    /// <see cref="ParseException"/> → conta em <c>items_failed</c> e reporta <c>BlockDetectedAsync</c>).
    /// </summary>
    public async Task<IResponse?> GotoAsync(IPage page, string url, PageVisitOptions? options, CancellationToken ct)
    {
        var domain = new Uri(url).Host;
        await throttle.WaitAsync(domain, ct);
        await HumanDelay.RandomAsync(options?.MinDelayMs ?? 1500, options?.MaxDelayMs ?? 6000, ct);

        var sw = Stopwatch.StartNew();
        var resp = await page.GotoAsync(url, new()
        {
            WaitUntil = options?.WaitUntil ?? WaitUntilState.DOMContentLoaded,
            Timeout = 45_000,
        });
        var html = await page.ContentAsync();
        metrics.PageTimeMs.Record(sw.Elapsed.TotalMilliseconds,
            new("platform", options?.Platform ?? "?"), new("page_type", options?.PageType ?? "?"));

        var signal = detector.Inspect(resp, html, page.Url);
        if (signal is BlockSignal.HardBlock or BlockSignal.Captcha or BlockSignal.LoginRedirect)
            throw new BlockedException(domain, signal, url, resp?.Status);
        return resp;
    }
}

/// <summary>Opções de uma navegação via <see cref="PageVisit"/>.</summary>
/// <param name="Platform">Tag <c>platform</c> da métrica <c>page_time</c>.</param>
/// <param name="PageType">Tag <c>page_type</c> da métrica (ex.: <c>search</c>, <c>product</c>).</param>
/// <param name="MinDelayMs">Delay humano mínimo (default 1500 ms).</param>
/// <param name="MaxDelayMs">Delay humano máximo (default 6000 ms).</param>
/// <param name="WaitUntil">Estado de carregamento aguardado (default <c>DOMContentLoaded</c>).</param>
public sealed record PageVisitOptions(
    string? Platform = null,
    string? PageType = null,
    int? MinDelayMs = null,
    int? MaxDelayMs = null,
    WaitUntilState? WaitUntil = null);

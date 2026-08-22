using System.Globalization;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.AntiBot.Captcha;
using ChinaMarket.Scraping.Core.Browser;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>
/// Trata o slider CAPTCHA do AliExpress (baxia/punish, §5.2): screenshot para a fila humana e
/// tentativa em ordem — solvers de API primeiro, humano por último. O solver automático de arrasto
/// (<c>SliderDragSolver</c>) fica para a fase 06: o AliExpress costuma detectá-lo; a estratégia
/// primária é <b>evitar</b> o desafio (proxy residencial + throttle + sessão reutilizada) e o
/// circuit breaker pausa o domínio quando ele se repete.
/// </summary>
public sealed class SliderCaptchaHandler(
    IEnumerable<ICaptchaSolver> solvers,
    ChinaMarketMetrics metrics,
    IOptions<BrowserOptions> browserOpt,
    ILogger<SliderCaptchaHandler> log)
{
    /// <summary>Ordem: solvers de API (se houver) → humano. <c>true</c> se a página voltou ao normal.</summary>
    public async Task<bool> TryResolveAsync(IPage page, ScrapeContext ctx, CancellationToken ct)
    {
        var shot = Path.Combine(
            browserOpt.Value.TraceDir,
            ctx.ScrapeRunId.ToString(CultureInfo.InvariantCulture),
            $"captcha-{DateTimeOffset.UtcNow:HHmmss}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
        try
        {
            await page.ScreenshotAsync(new() { Path = shot, FullPage = false });
        }
        catch (PlaywrightException ex)
        {
            log.LogWarning(ex, "Screenshot do CAPTCHA falhou; a fila humana segue sem imagem");
        }

        var challenge = new CaptchaChallenge(
            Guid.NewGuid(), PlatformCode.AliExpress, "slider", page.Url, shot, Guid.Empty, ctx.ScrapeRunId);

        foreach (var solver in solvers.OrderBy(s => s.Name == "human" ? 1 : 0))
        {
            ct.ThrowIfCancellationRequested();
            var r = await solver.SolveAsync(challenge, page, ct);
            metrics.CaptchasSolved.Add(r.Solved ? 1 : 0, new("platform", "AliExpress"), new("solver", solver.Name));
            if (r.Solved)
            {
                await HumanDelay.RandomAsync(2000, 4000, ct);
                return true;
            }

            log.LogWarning("Solver {Solver} não resolveu o CAPTCHA em {Url}: {Error}", solver.Name, page.Url, r.Error);
        }

        return false;
    }
}

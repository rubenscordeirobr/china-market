using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>
/// Fila humana (§5.1 L5): grava <c>captcha_request</c> (Pending), publica <c>captcha:requested</c>
/// no Redis e espera o desafio sumir da página (humano resolve no browser headed em dev; a UI com
/// screenshot + noVNC chega nas fases 05/06). Timeout → marca <c>Expired</c> e devolve Unsolved.
/// </summary>
public sealed class HumanQueueCaptchaSolver(
    IDbContextFactory<AppDbContext> factory,
    IProgressPublisher publisher,
    IOptions<CaptchaOptions> opt,
    TimeProvider clock) : ICaptchaSolver
{
    /// <summary>Canal Redis Pub/Sub do pedido (a UI da fila humana assina este canal).</summary>
    public const string Channel = "captcha:requested";

    /// <inheritdoc />
    public string Name => "human";

    /// <inheritdoc />
    public async Task<CaptchaResult> SolveAsync(CaptchaChallenge challenge, IPage page, CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            db.CaptchaRequests.Add(new CaptchaRequest
            {
                Id = challenge.Id,
                Platform = challenge.Platform,
                Kind = challenge.Kind,
                PageUrl = challenge.PageUrl,
                ScreenshotPath = challenge.ScreenshotPath,
                Status = CaptchaStatus.Pending,
                CreatedAt = clock.GetUtcNow().ToUniversalTime(),
            });
            await db.SaveChangesAsync(ct);
        }

        await publisher.PublishAsync(Channel, challenge, ct);

        var until = clock.GetUtcNow().Add(opt.Value.HumanTimeout);
        while (clock.GetUtcNow() < until)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(opt.Value.PollInterval, ct);
            if (!await IsChallengeVisibleAsync(page))
            {
                await SetStatusAsync(challenge.Id, CaptchaStatus.Solved, clock.GetUtcNow().ToUniversalTime(), ct);
                return new CaptchaResult(true, Name);
            }
        }

        await SetStatusAsync(challenge.Id, CaptchaStatus.Expired, resolvedAt: null, ct);
        return new CaptchaResult(false, Name, Error: "timeout da fila humana");
    }

    /// <summary>O desafio ainda está visível? (CSS de <see cref="CaptchaOptions.ChallengeCss"/> — configuração, não código).</summary>
    private async Task<bool> IsChallengeVisibleAsync(IPage page)
    {
        try
        {
            return await page.Locator(opt.Value.ChallengeCss).First.IsVisibleAsync();
        }
        catch (PlaywrightException)
        {
            // Página navegou/fechou durante a checagem: trata como "desafio sumiu" na próxima volta
            return true;
        }
    }

    private async Task SetStatusAsync(Guid id, CaptchaStatus status, DateTimeOffset? resolvedAt, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.CaptchaRequests.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, status)
            .SetProperty(x => x.ResolvedAt, resolvedAt), ct);
    }
}

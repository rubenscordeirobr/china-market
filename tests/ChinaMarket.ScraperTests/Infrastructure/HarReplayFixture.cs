using ChinaMarket.Scraping.Core.Browser;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Browser real (Chromium) + replay de HAR: <c>RouteFromHARAsync</c> com
/// <see cref="HarNotFound.Abort"/> — request fora do HAR é abortada, NUNCA vai à internet
/// (critério de aceite 4 do spec 01-07).
/// </summary>
public sealed class HarReplayFixture : IAsyncLifetime
{
    /// <summary>Pool real de browsers (mesma implementação de produção, 01-01).</summary>
    public IBrowserProvider Browsers { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Browsers = new PlaywrightBrowserPool(
            Options.Create(new BrowserOptions { DefaultProfile = BrowserLaunchProfile.Headless, MaxContexts = 2 }),
            NullLogger<PlaywrightBrowserPool>.Instance);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Context pt-BR com replay do HAR <c>Fixtures/{site}/har/{harName}.har</c> e uma página nova.
    /// O chamador é dono do <see cref="IPage.Context"/> e deve <c>CloseAsync</c>.
    /// </summary>
    public async Task<IPage> PageFromHarAsync(string site, string harName, CancellationToken ct)
    {
        var ctx = await Browsers.NewContextAsync(
            BrowserLaunchProfile.Headless,
            new() { Locale = "pt-BR", TimezoneId = "America/Sao_Paulo" },
            ct);
        await ctx.RouteFromHARAsync(FixtureLoader.HarPath(site, harName), new()
        {
            NotFound = HarNotFound.Abort,   // fail-closed: URL ausente do HAR → abort, sem internet
            Update = false,
        });
        return await ctx.NewPageAsync();
    }

    public Task DisposeAsync() => Browsers.DisposeAsync().AsTask();
}

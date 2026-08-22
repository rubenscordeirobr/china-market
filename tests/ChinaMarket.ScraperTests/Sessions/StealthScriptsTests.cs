using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Scraping.Core.State;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

[Trait("Category", "Browser")]
public sealed class StealthScriptsTests
{
    private static readonly BrowserFingerprint Fp = new(
        Id: "test-win",
        UserAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
        Width: 1920, Height: 1080, DeviceScaleFactor: 1, Platform: "Win32",
        HardwareConcurrency: 8, DeviceMemory: 8,
        WebglVendor: "Google Inc. (NVIDIA)",
        WebglRenderer: "ANGLE (NVIDIA, NVIDIA GeForce GTX 1650 Direct3D11 vs_5_0 ps_5_0, D3D11)",
        Languages: ["pt-BR", "pt", "en-US", "en"]);

    [Fact] // Cenário 8
    public async Task Context_com_stealth_esconde_webdriver_e_fixa_locale_timezone_webgl()
    {
        await using var pool = new PlaywrightBrowserPool(
            Options.Create(new BrowserOptions()), NullLogger<PlaywrightBrowserPool>.Instance);

        var states = Substitute.For<ISessionStateStore>();
        states.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        // Perfil Headless clássico (o HeadlessNew falha ao spawnar em alguns ambientes de CI/sandbox).
        var browserOptions = Options.Create(new BrowserOptions { DefaultProfile = BrowserLaunchProfile.Headless });
        var factory = new PlaywrightSessionFactory(pool, states, browserOptions);

        var ctx = await factory.CreateContextAsync(Guid.NewGuid(), Fp, proxy: null, proxyPassword: null, CancellationToken.None);
        try
        {
            var page = await ctx.NewPageAsync();
            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "stealth-check.html");
            await page.GotoAsync(new Uri(htmlPath).AbsoluteUri);

            var webdriver = await page.EvaluateAsync<object?>("() => navigator.webdriver");
            webdriver.Should().BeNull("navigator.webdriver deve ser undefined");

            (await page.EvaluateAsync<string>("() => navigator.languages[0]")).Should().Be("pt-BR");
            (await page.EvaluateAsync<string>("() => Intl.DateTimeFormat().resolvedOptions().timeZone")).Should().Be("America/Sao_Paulo");
            (await page.EvaluateAsync<int>("() => navigator.hardwareConcurrency")).Should().Be(8);
            (await page.EvaluateAsync<string>("() => navigator.platform")).Should().Be("Win32");
            (await page.EvaluateAsync<int>("() => navigator.plugins.length")).Should().BeGreaterThan(0);

            var renderer = await page.EvaluateAsync<string?>("() => window.__stealth().webglRenderer");
            renderer.Should().Be(Fp.WebglRenderer, "o WebGL renderer deve refletir o perfil");
        }
        finally
        {
            await ctx.CloseAsync();
        }
    }
}

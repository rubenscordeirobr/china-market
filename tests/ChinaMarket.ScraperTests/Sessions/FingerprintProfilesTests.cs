using System.Text.RegularExpressions;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Fingerprints;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

[Trait("Category", "Browser")]
public sealed partial class FingerprintProfilesTests
{
    private static JsonFingerprintStore Store() =>
        new(Path.Combine(AppContext.BaseDirectory, "Fingerprints", "profiles.pt-BR.json"));

    [GeneratedRegex(@"Chrome/(\d+)")]
    private static partial Regex ChromeMajor();

    [Fact]
    public void Tem_pelo_menos_12_perfis()
    {
        Store().All.Should().HaveCountGreaterThanOrEqualTo(12);
    }

    [Fact]
    public void Perfis_sao_coerentes()
    {
        foreach (var fp in Store().All)
        {
            fp.Languages[0].Should().Be("pt-BR", "todo perfil é pt-BR");
            fp.Locale.Should().Be("pt-BR");
            fp.TimezoneId.Should().Be("America/Sao_Paulo");
            fp.Width.Should().BeGreaterThan(0);
            fp.Height.Should().BeGreaterThan(0);
            fp.HardwareConcurrency.Should().BeGreaterThan(0);
            fp.WebglRenderer.Should().NotBeNullOrWhiteSpace();
            fp.WebglVendor.Should().NotBeNullOrWhiteSpace();

            // UA ↔ platform coerentes
            if (fp.UserAgent.Contains("Windows", StringComparison.Ordinal))
                fp.Platform.Should().Be("Win32");
            else if (fp.UserAgent.Contains("Macintosh", StringComparison.Ordinal))
                fp.Platform.Should().Be("MacIntel");
            else if (fp.UserAgent.Contains("Linux", StringComparison.Ordinal))
                fp.Platform.Should().Be("Linux x86_64");
        }
    }

    [Fact]
    public async Task UaMajorMatchesPlaywrightChromium()
    {
        await using var pool = new PlaywrightBrowserPool(
            Options.Create(new BrowserOptions()), NullLogger<PlaywrightBrowserPool>.Instance);
        var browser = await pool.GetBrowserAsync(BrowserLaunchProfile.Headless, CancellationToken.None);

        var chromiumMajor = browser.Version.Split('.')[0];

        foreach (var fp in Store().All)
        {
            var m = ChromeMajor().Match(fp.UserAgent);
            m.Success.Should().BeTrue($"UA do perfil {fp.Id} deve conter Chrome/<major>");
            m.Groups[1].Value.Should().Be(chromiumMajor,
                $"o major do Chrome no perfil {fp.Id} deve bater com o Chromium do Playwright ({browser.Version})");
        }
    }
}

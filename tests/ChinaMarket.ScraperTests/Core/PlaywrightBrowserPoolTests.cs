using ChinaMarket.Scraping.Core.Browser;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

/// <summary>Testes que exigem Chromium instalado (imagem Playwright no CI; local: <c>playwright install chromium</c>).</summary>
[Trait("Category", "Browser")]
public sealed class PlaywrightBrowserPoolTests
{
    private static PlaywrightBrowserPool CreatePool(int maxContexts) =>
        new(Options.Create(new BrowserOptions { MaxContexts = maxContexts }),
            NullLogger<PlaywrightBrowserPool>.Instance);

    [Fact]
    public async Task MaxContexts_2_terceiro_context_so_abre_apos_liberar_um()
    {
        // Critério de aceite 7
        await using var pool = CreatePool(2);
        var c1 = await pool.NewContextAsync(BrowserLaunchProfile.Headless, new(), CancellationToken.None);
        var c2 = await pool.NewContextAsync(BrowserLaunchProfile.Headless, new(), CancellationToken.None);
        pool.OpenContexts.Should().Be(2);

        var third = pool.NewContextAsync(BrowserLaunchProfile.Headless, new(), CancellationToken.None);
        await Task.Delay(500);
        third.IsCompleted.Should().BeFalse("o 3º context deve esperar a liberação de um dos 2 abertos");
        pool.OpenContexts.Should().Be(2);

        await c1.DisposeAsync();
        var c3 = await third.WaitAsync(TimeSpan.FromSeconds(15));
        pool.OpenContexts.Should().BeLessThanOrEqualTo(2, "OpenContexts nunca pode exceder MaxContexts");

        await c2.DisposeAsync();
        await c3.DisposeAsync();
    }

    [Fact]
    public async Task Browser_relancado_apos_disconnect()
    {
        await using var pool = CreatePool(2);
        var b1 = await pool.GetBrowserAsync(BrowserLaunchProfile.Headless, CancellationToken.None);
        b1.IsConnected.Should().BeTrue();

        await b1.CloseAsync(); // simula crash/disconnect do Chromium

        var b2 = await pool.GetBrowserAsync(BrowserLaunchProfile.Headless, CancellationToken.None);
        b2.IsConnected.Should().BeTrue();
        b2.Should().NotBeSameAs(b1, "o pool deve relançar o browser após o disconnect");
    }
}

/// <summary>Guardas do pool que não precisam de Chromium.</summary>
[Trait("Category", "ScrapingCore")]
public sealed class PlaywrightBrowserPoolGuardTests
{
    [Fact]
    public async Task Headed_fora_de_Development_lanca_InvalidOperation()
    {
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns("Production");

        await using var pool = new PlaywrightBrowserPool(
            Options.Create(new BrowserOptions()), NullLogger<PlaywrightBrowserPool>.Instance, env);

        var act = () => pool.GetBrowserAsync(BrowserLaunchProfile.Headed, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}

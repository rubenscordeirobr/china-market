using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Browser;

/// <summary>Provedor do browser compartilhado do processo (1 browser por worker, N contexts).</summary>
public interface IBrowserProvider : IAsyncDisposable
{
    /// <summary>Browser compartilhado do processo (lazy). Uma instância por worker; contexts por sessão.</summary>
    public Task<IBrowser> GetBrowserAsync(BrowserLaunchProfile profile, CancellationToken ct);

    /// <summary>Cria um context isolado. O chamador é dono e deve <c>DisposeAsync</c>.</summary>
    public Task<IBrowserContext> NewContextAsync(BrowserLaunchProfile profile, BrowserNewContextOptions options, CancellationToken ct);

    /// <summary>Contexts abertos no momento (nunca excede <see cref="BrowserOptions.MaxContexts"/>).</summary>
    public int OpenContexts { get; }
}

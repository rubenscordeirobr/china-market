using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Browser;

/// <summary>
/// Pool singleton: 1 browser por processo worker (lazy, relançado após disconnect) e N contexts
/// simultâneos limitados por <see cref="BrowserOptions.MaxContexts"/> (SemaphoreSlim).
/// </summary>
public sealed class PlaywrightBrowserPool(
    IOptions<BrowserOptions> opt,
    ILogger<PlaywrightBrowserPool> log,
    IHostEnvironment? environment = null) : IBrowserProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _contexts = new(opt.Value.MaxContexts, opt.Value.MaxContexts);
    private readonly Dictionary<BrowserLaunchProfile, IBrowser> _browsers = [];
    private IPlaywright? _pw;
    private int _open;

    /// <inheritdoc />
    public int OpenContexts => _open;

    /// <inheritdoc />
    public async Task<IBrowser> GetBrowserAsync(BrowserLaunchProfile profile, CancellationToken ct)
    {
        if (profile == BrowserLaunchProfile.Headed && !IsDevelopment())
            throw new InvalidOperationException(
                "Perfil Headed só é permitido em Development (DOTNET_ENVIRONMENT=Development).");

        await _gate.WaitAsync(ct);
        try
        {
            if (_browsers.TryGetValue(profile, out var existing) && existing.IsConnected)
                return existing;

            _pw ??= await Playwright.CreateAsync();
            var args = new List<string> { "--disable-blink-features=AutomationControlled", "--no-first-run", "--lang=pt-BR" };
            if (profile == BrowserLaunchProfile.HeadlessNew)
                args.Add("--headless=new");

            var browser = await _pw.Chromium.LaunchAsync(new()
            {
                // HeadlessNew usa o arg --headless=new; Headed roda com janela
                Headless = profile != BrowserLaunchProfile.Headed && profile != BrowserLaunchProfile.HeadlessNew,
                Args = args,
                ExecutablePath = opt.Value.ExecutablePath,
            });
            browser.Disconnected += (_, _) =>
                log.LogWarning("Browser {Profile} desconectou; será relançado no próximo uso", profile);
            _browsers[profile] = browser;
            return browser;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IBrowserContext> NewContextAsync(BrowserLaunchProfile profile, BrowserNewContextOptions options, CancellationToken ct)
    {
        await _contexts.WaitAsync(ct);                       // limita N contexts simultâneos
        try
        {
            var browser = await GetBrowserAsync(profile, ct);
            var context = await browser.NewContextAsync(options);
            Interlocked.Increment(ref _open);
            context.Close += (_, _) =>
            {
                Interlocked.Decrement(ref _open);
                _contexts.Release();
            };
            return context;
        }
        catch
        {
            _contexts.Release();
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
            await browser.CloseAsync();
        _pw?.Dispose();
        _gate.Dispose();
        _contexts.Dispose();
    }

    private bool IsDevelopment() =>
        environment?.IsDevelopment()
        ?? string.Equals(
            Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            Environments.Development,
            StringComparison.OrdinalIgnoreCase);
}

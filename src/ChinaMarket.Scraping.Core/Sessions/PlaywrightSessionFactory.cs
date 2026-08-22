using ChinaMarket.Core.Entities;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.State;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Proxy = ChinaMarket.Core.Entities.Proxy;

namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>
/// Cria o <see cref="IBrowserContext"/> de uma sessão conforme §5.3: locale pt-BR, timezone
/// America/Sao_Paulo, geolocalização, proxy, <c>storageState</c> em memória e o stealth init script.
/// </summary>
public sealed class PlaywrightSessionFactory(IBrowserProvider browsers, ISessionStateStore states, IOptions<BrowserOptions> bo)
{
    /// <summary>Monta o context isolado da sessão (o chamador é dono e deve fechá-lo).</summary>
    public async Task<IBrowserContext> CreateContextAsync(Guid sessionId, BrowserFingerprint fp, Proxy? proxy, string? proxyPassword, CancellationToken ct)
    {
        var state = await states.LoadAsync(sessionId, ct);
        var options = new BrowserNewContextOptions
        {
            UserAgent = fp.UserAgent,
            ViewportSize = new ViewportSize { Width = fp.Width, Height = fp.Height },
            DeviceScaleFactor = fp.DeviceScaleFactor,
            Locale = fp.Locale,
            TimezoneId = fp.TimezoneId,
            Geolocation = new Geolocation { Latitude = (float)fp.Latitude, Longitude = (float)fp.Longitude },
            Permissions = ["geolocation"],
            ExtraHTTPHeaders = new Dictionary<string, string> { ["Accept-Language"] = "pt-BR,pt;q=0.9,en;q=0.8" },
            Proxy = proxy is null ? null : new Microsoft.Playwright.Proxy
            {
                Server = $"http://{proxy.Host}:{proxy.Port}",
                Username = proxy.Username,
                Password = proxyPassword,
            },
            StorageState = state, // JSON em claro, só em memória
            IgnoreHTTPSErrors = false,
        };
        var ctx = await browsers.NewContextAsync(bo.Value.DefaultProfile, options, ct);
        await ctx.AddInitScriptAsync(StealthScripts.Render(fp));
        return ctx;
    }
}

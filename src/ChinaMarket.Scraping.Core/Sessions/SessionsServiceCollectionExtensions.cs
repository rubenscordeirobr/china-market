using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Proxies;
using ChinaMarket.Scraping.Core.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>Registro do SessionManager, pool de proxies, fingerprints e state store (spec 01-02).</summary>
public static class SessionsServiceCollectionExtensions
{
    /// <summary>
    /// Registra <see cref="ISessionManager"/> e dependências. Pré-requisitos no Program.cs: os serviços
    /// de <c>AddChinaMarketScraping</c> (01-01, <c>IBrowserProvider</c>), <c>AddChinaMarketData</c>,
    /// <c>AddChinaMarketRedis</c> (<c>IConnectionMultiplexer</c>) e
    /// <c>AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext&lt;AppDbContext&gt;()</c>.
    /// </summary>
    public static IServiceCollection AddChinaMarketSessions(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<SessionOptions>(cfg.GetSection(SessionOptions.Section));
        services.Configure<ProxyOptions>(cfg.GetSection(ProxyOptions.Section));
        services.AddSingleton<IProxyPool, DbProxyPool>();
        services.AddSingleton<IFingerprintStore>(_ =>
            new JsonFingerprintStore(Path.Combine(AppContext.BaseDirectory, "Fingerprints", "profiles.pt-BR.json")));
        services.AddSingleton<ISessionStateStore, DbSessionStateStore>();
        services.AddSingleton<PlaywrightSessionFactory>();
        services.AddSingleton<ISessionManager, SessionManager>();
        services.AddHostedService<ProxyImporter>();
        return services;
    }
}

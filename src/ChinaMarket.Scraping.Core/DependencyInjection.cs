using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChinaMarket.Scraping.Core;

/// <summary>Registro dos serviços de scraping — consumido pelos workers no 01-05.</summary>
public static class ScrapingServiceCollectionExtensions
{
    /// <summary>
    /// Registra browser pool, seletores, throttle, detector de bloqueio, pipelines de resiliência e
    /// <see cref="PageVisit"/>. Pré-requisitos no Program.cs do worker: <c>AddChinaMarketRedis</c>
    /// (00-06) e <c>AddChinaMarketTelemetry</c> (00-07). <c>ISessionManager</c> é adicionado por
    /// <c>AddChinaMarketSessions</c> (01-02).
    /// </summary>
    public static IServiceCollection AddChinaMarketScraping(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<BrowserOptions>(cfg.GetSection(BrowserOptions.Section));
        services.Configure<ThrottleOptions>(cfg.GetSection(ThrottleOptions.Section));
        services.Configure<BlockDetectorOptions>(cfg.GetSection(BlockDetectorOptions.Section));
        services.AddSingleton<IBrowserProvider, PlaywrightBrowserPool>();
        services.AddSingleton(_ => new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")));
        services.AddSingleton<DomainThrottle>();
        services.AddSingleton<IDomainThrottle>(sp => sp.GetRequiredService<DomainThrottle>());
        services.AddSingleton<BlockDetector>();
        services.AddSingleton<ScrapeResiliencePipelines>();
        services.AddSingleton<PageVisit>();
        return services;
    }
}

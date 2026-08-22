using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Core.Fx;

/// <summary>Registro do módulo de câmbio (Web e, futuramente, Workers que precisem de cotação).</summary>
public static class FxExtensions
{
    /// <summary>
    /// Registra <see cref="FxOptions"/>, o <see cref="IFxQuoteSource"/> (HttpClient tipado com
    /// resilience handler: 3 retries + circuit breaker) e o <see cref="IFxRateProvider"/> singleton.
    /// </summary>
    public static IServiceCollection AddChinaMarketFx(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<FxOptions>(cfg.GetSection(FxOptions.Section));
        services.AddHttpClient<IFxQuoteSource, AwesomeApiClient>((sp, c) =>
        {
            c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<FxOptions>>().Value.AwesomeApiBaseUrl);
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("ChinaMarket/1.0");
        })
        .AddStandardResilienceHandler(o =>
        {
            o.Retry.MaxRetryAttempts = 3;
            o.Retry.Delay = TimeSpan.FromSeconds(1);
            o.CircuitBreaker.FailureRatio = 0.5;
            o.CircuitBreaker.SamplingDuration = TimeSpan.FromMinutes(2);
        });
        services.AddSingleton<IFxRateProvider, FxRateProvider>();
        return services;
    }
}

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace ChinaMarket.Core.Realtime;

/// <summary>Registro do Redis (multiplexer único) e do canal de progresso Pub/Sub (Web e Workers).</summary>
public static class RedisExtensions
{
    /// <summary>
    /// Registra <see cref="IConnectionMultiplexer"/> singleton a partir de <c>ConnectionStrings:Redis</c>
    /// (fallback <c>localhost:6379,abortConnect=false</c> — appsettings versionados trazem a chave vazia),
    /// mais <see cref="IProgressPublisher"/>/<see cref="IProgressSubscriber"/>.
    /// </summary>
    public static IServiceCollection AddChinaMarketRedis(this IServiceCollection services, IConfiguration cfg)
    {
        var cs = cfg.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(cs))
            cs = "localhost:6379,abortConnect=false";
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(cs));
        services.AddSingleton<IProgressPublisher, RedisProgressPublisher>();
        services.AddSingleton<IProgressSubscriber, RedisProgressSubscriber>();
        return services;
    }
}

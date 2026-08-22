using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace ChinaMarket.Core.Realtime;

/// <summary>Publicação de progresso via Redis Pub/Sub com payload JSON (enums como string).</summary>
public sealed class RedisProgressPublisher(IConnectionMultiplexer redis, ILogger<RedisProgressPublisher> log) : IProgressPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    /// <inheritdoc />
    public async Task PublishAsync<T>(string channel, T message, CancellationToken ct = default) where T : class
    {
        var payload = JsonSerializer.Serialize(message, Json);
        var receivers = await redis.GetSubscriber().PublishAsync(RedisChannel.Literal(channel), payload);
        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("Pub {Channel} {Type} → {Receivers} assinantes", channel, typeof(T).Name, receivers);
    }
}

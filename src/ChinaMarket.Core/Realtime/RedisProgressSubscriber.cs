using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace ChinaMarket.Core.Realtime;

/// <summary>Assinatura de progresso via Redis Pub/Sub com payload JSON (enums como string).</summary>
public sealed class RedisProgressSubscriber(IConnectionMultiplexer redis, ILogger<RedisProgressSubscriber> log) : IProgressSubscriber
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    /// <inheritdoc />
    public async Task SubscribeAsync<T>(string channel, Func<T, CancellationToken, Task> handler, CancellationToken ct) where T : class
    {
        var queue = await redis.GetSubscriber().SubscribeAsync(RedisChannel.Literal(channel));
        queue.OnMessage(async msg =>
        {
            try
            {
                var payload = (string?)msg.Message;
                if (string.IsNullOrWhiteSpace(payload))
                    return;
                var value = JsonSerializer.Deserialize<T>(payload, Json);
                if (value is not null)
                    await handler(value, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Falha ao processar mensagem de {Channel}", channel);
            }
        });
        ct.Register(() => queue.Unsubscribe());
    }
}

namespace ChinaMarket.Core.Realtime;

/// <summary>Publica eventos de progresso em um canal (Redis Pub/Sub). Usado pelos Workers.</summary>
public interface IProgressPublisher
{
    /// <summary>Serializa <paramref name="message"/> como JSON (enums como string) e publica em <paramref name="channel"/>.</summary>
    public Task PublishAsync<T>(string channel, T message, CancellationToken ct = default) where T : class;
}

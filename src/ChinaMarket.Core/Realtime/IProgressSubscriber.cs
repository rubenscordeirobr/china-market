namespace ChinaMarket.Core.Realtime;

/// <summary>Assina eventos de progresso de um canal (Redis Pub/Sub). Usado pelo Web (broadcaster → SignalR).</summary>
public interface IProgressSubscriber
{
    /// <summary>
    /// Assina <paramref name="channel"/> e invoca <paramref name="handler"/> a cada mensagem deserializada.
    /// A assinatura é desfeita quando <paramref name="ct"/> for cancelado.
    /// </summary>
    public Task SubscribeAsync<T>(string channel, Func<T, CancellationToken, Task> handler, CancellationToken ct) where T : class;
}

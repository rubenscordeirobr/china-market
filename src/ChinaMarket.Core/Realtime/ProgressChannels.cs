namespace ChinaMarket.Core.Realtime;

/// <summary>Canais Redis Pub/Sub de eventos de progresso Workers → Web (arquitetura §1).</summary>
public static class ProgressChannels
{
    /// <summary>Canal de <c>OrderStepChanged</c> (agente purchase-bot).</summary>
    public const string Orders = "orders:progress";

    /// <summary>Canal de <c>ScrapeRunUpdated</c>.</summary>
    public const string Scrapes = "scrapes:progress";
}

namespace ChinaMarket.Core.Messaging;

/// <summary>Nomes das filas RabbitMQ (arquitetura §1: scrape.supplier · scrape.marketplace · match · purchase).</summary>
public static class Queues
{
    /// <summary>Fila (quorum) do Supplier Scraper — Rakumart/AliExpress.</summary>
    public const string ScrapeSupplier = "scrape.supplier";

    /// <summary>Fila (quorum) do Marketplace Scraper — Mercado Livre/Shopee.</summary>
    public const string ScrapeMarketplace = "scrape.marketplace";

    /// <summary>Fila do motor de match (consumer chega na fase 03).</summary>
    public const string Match = "match";

    /// <summary>Fila (clássica, <c>x-max-priority=10</c>) do Purchase Bot — quorum não suporta prioridade.</summary>
    public const string Purchase = "purchase";
}

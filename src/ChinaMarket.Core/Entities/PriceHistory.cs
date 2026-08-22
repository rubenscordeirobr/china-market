using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>
/// Ponto da série temporal de preços. Hypertable TimescaleDB <c>price_history</c> —
/// sem PK surrogate: chave composta <c>(entity_type, entity_id, captured_at)</c>,
/// pois o Timescale exige a coluna de tempo em toda PK/unique.
/// </summary>
public sealed class PriceHistory
{
    public PriceEntityType EntityType { get; set; }
    public long EntityId { get; set; }
    public decimal Price { get; set; }
    public Currency Currency { get; set; }
    public decimal PriceBrl { get; set; }
    public decimal? FxRate { get; set; }
    public int? SoldCount { get; set; }
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
}

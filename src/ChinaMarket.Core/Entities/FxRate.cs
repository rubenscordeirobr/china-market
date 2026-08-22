using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Cotação de câmbio capturada periodicamente. Tabela <c>fx_rate</c>.</summary>
public sealed class FxRate
{
    public long Id { get; set; }
    public FxPair Pair { get; set; }
    public decimal Rate { get; set; }
    public string Source { get; set; } = null!;
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
}

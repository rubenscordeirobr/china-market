using System.Text.Json;

namespace ChinaMarket.Core.Entities;

/// <summary>
/// Exemplo rotulado por revisão humana de match (arquitetura §3.2, estágio 6) —
/// base de treino/avaliação do funil. Tabela <c>match_label</c>.
/// </summary>
public sealed class MatchLabel
{
    public long Id { get; set; }
    public long ProductMatchId { get; set; }

    /// <summary><c>true</c> = mesmo produto; <c>false</c> = produtos diferentes.</summary>
    public bool Label { get; set; }

    public Guid LabeledBy { get; set; }
    public JsonDocument Features { get; set; } = JsonDocument.Parse("{}");
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ProductMatch ProductMatch { get; set; } = null!;
}

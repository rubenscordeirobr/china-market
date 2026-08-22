using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Match produto-fornecedor ↔ anúncio-marketplace produzido pelo funil de IA. Tabela <c>product_match</c>.</summary>
public sealed class ProductMatch
{
    public long Id { get; set; }
    public long SupplierProductId { get; set; }
    public long MarketplaceListingId { get; set; }

    /// <summary>Similaridade de cosseno dos embeddings (0–1).</summary>
    public decimal SimilarityScore { get; set; }

    public decimal? LlmConfidence { get; set; }
    public MatchStatus Status { get; set; } = MatchStatus.Review;
    public MatchMethod? Method { get; set; }
    public JsonDocument? LlmRationale { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public SupplierProduct SupplierProduct { get; set; } = null!;
    public MarketplaceListing MarketplaceListing { get; set; } = null!;
    public ICollection<MatchLabel> Labels { get; set; } = [];
}

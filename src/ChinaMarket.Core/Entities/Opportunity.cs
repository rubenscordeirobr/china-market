namespace ChinaMarket.Core.Entities;

/// <summary>Oportunidade de arbitragem com margem calculada (arquitetura §2.3). Tabela <c>opportunity</c>.</summary>
public sealed class Opportunity
{
    public long Id { get; set; }
    public long ProductMatchId { get; set; }
    public decimal CostUnitBrl { get; set; }

    /// <summary>Custo + frete + impostos, por unidade.</summary>
    public decimal LandedCostBrl { get; set; }

    public decimal SellPriceBrl { get; set; }
    public decimal MarketplaceFeeBrl { get; set; }
    public decimal NetMarginBrl { get; set; }
    public decimal MarginPct { get; set; }
    public decimal? DemandScore { get; set; }
    public decimal? OpportunityScore { get; set; }
    public DateTimeOffset ComputedAt { get; set; } = DateTimeOffset.UtcNow;

    public ProductMatch Match { get; set; } = null!;
}

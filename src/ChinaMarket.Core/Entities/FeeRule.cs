using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>
/// Comissão/tarifa de marketplace versionada por data (arquitetura §2.3).
/// Comissões nunca ficam hard-coded no código. Tabela <c>fee_rule</c>.
/// </summary>
public sealed class FeeRule
{
    public int Id { get; set; }
    public short PlatformId { get; set; }

    /// <summary>Tipo de anúncio; <c>null</c> = regra vale para qualquer tipo.</summary>
    public ListingType? ListingType { get; set; }

    public decimal CommissionPct { get; set; }
    public decimal FixedFeeBrl { get; set; }

    /// <summary>Preço máximo do item ao qual a taxa fixa se aplica (ex.: ML &lt; R$79).</summary>
    public decimal? FixedFeeMaxPriceBrl { get; set; }

    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }

    public Platform Platform { get; set; } = null!;
}

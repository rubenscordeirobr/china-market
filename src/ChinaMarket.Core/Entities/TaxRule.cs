namespace ChinaMarket.Core.Entities;

/// <summary>
/// Regra fiscal versionada por data (II Remessa Conforme + ICMS por UF, arquitetura §2.3).
/// Alíquotas nunca ficam hard-coded no código. Tabela <c>tax_rule</c>.
/// </summary>
public sealed class TaxRule
{
    public int Id { get; set; }

    /// <summary>UF de destino (<c>char(2)</c>).</summary>
    public string Uf { get; set; } = null!;

    public decimal ImportDutyPct { get; set; }
    public decimal IcmsPct { get; set; }
    public decimal DeMinimisUsd { get; set; }
    public DateOnly ValidFrom { get; set; }
    public DateOnly? ValidTo { get; set; }
}

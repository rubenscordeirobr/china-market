namespace ChinaMarket.Core.Entities;

/// <summary>Vendedor em uma plataforma (fornecedor ou marketplace). Tabela <c>seller</c>.</summary>
public sealed class Seller
{
    public long Id { get; set; }
    public short PlatformId { get; set; }
    public string ExternalId { get; set; } = null!;
    public string? Name { get; set; }
    public decimal? Rating { get; set; }
    public int ReviewsCount { get; set; }
    public int SalesCount { get; set; }

    /// <summary>Score composto calculado (arquitetura §2.4).</summary>
    public decimal? Score { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Platform Platform { get; set; } = null!;
}

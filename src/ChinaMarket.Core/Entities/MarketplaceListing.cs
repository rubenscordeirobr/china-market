using System.Text.Json;
using ChinaMarket.Core.Enums;
using Pgvector;

namespace ChinaMarket.Core.Entities;

/// <summary>Anúncio coletado em um marketplace brasileiro (ML/Shopee). Tabela <c>marketplace_listing</c>.</summary>
public sealed class MarketplaceListing
{
    public long Id { get; set; }
    public short PlatformId { get; set; }
    public long? SellerId { get; set; }
    public string ExternalId { get; set; } = null!;
    public string Url { get; set; } = null!;
    public string TitleRaw { get; set; } = null!;
    public string TitleNormalized { get; set; } = null!;
    public Vector? TitleEmbedding { get; set; }
    public JsonDocument Attributes { get; set; } = JsonDocument.Parse("{}");
    public decimal CurrentPriceBrl { get; set; }
    public int? SoldCount { get; set; }
    public decimal? Rating { get; set; }
    public bool FreeShipping { get; set; }
    public ListingType? ListingType { get; set; }
    public string? ImageUrl { get; set; }
    public DateTimeOffset? LastScrapedAt { get; set; }

    public Platform Platform { get; set; } = null!;
    public Seller? Seller { get; set; }
    public ICollection<ProductMatch> Matches { get; set; } = [];
}

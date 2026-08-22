using System.Text.Json;
using ChinaMarket.Core.Enums;
using Pgvector;

namespace ChinaMarket.Core.Entities;

/// <summary>Produto coletado em um fornecedor (Rakumart/AliExpress). Tabela <c>supplier_product</c>.</summary>
public sealed class SupplierProduct
{
    public long Id { get; set; }
    public short PlatformId { get; set; }
    public int? CategoryId { get; set; }
    public long? SellerId { get; set; }
    public string ExternalId { get; set; } = null!;
    public string Url { get; set; } = null!;
    public string TitleRaw { get; set; } = null!;
    public string TitleNormalized { get; set; } = null!;
    public Vector? TitleEmbedding { get; set; }
    public JsonDocument Attributes { get; set; } = JsonDocument.Parse("{}");
    public int Moq { get; set; } = 1;
    public decimal CurrentPriceOrig { get; set; }
    public Currency Currency { get; set; }
    public decimal? ShippingEstimateBrl { get; set; }
    public decimal? WeightKg { get; set; }
    public string? ImageUrl { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public DateTimeOffset? LastScrapedAt { get; set; }

    public Platform Platform { get; set; } = null!;
    public Category? Category { get; set; }
    public Seller? Seller { get; set; }
    public ICollection<ProductVariant> Variants { get; set; } = [];
    public ICollection<ProductMatch> Matches { get; set; } = [];
}

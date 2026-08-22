using System.Text.Json;

namespace ChinaMarket.Core.Entities;

/// <summary>Variação (cor/modelo/capacidade) de um produto de fornecedor. Tabela <c>product_variant</c>.</summary>
public sealed class ProductVariant
{
    public long Id { get; set; }
    public long SupplierProductId { get; set; }
    public string? Sku { get; set; }
    public JsonDocument Options { get; set; } = JsonDocument.Parse("{}");
    public decimal PriceOrig { get; set; }
    public int? Stock { get; set; }

    /// <summary>Dica de seletor para o Purchase Worker localizar a variação na página.</summary>
    public string? SelectorHint { get; set; }

    public SupplierProduct SupplierProduct { get; set; } = null!;
}

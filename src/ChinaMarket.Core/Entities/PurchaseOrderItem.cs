namespace ChinaMarket.Core.Entities;

/// <summary>Item de um pedido de compra (aponta para a variação escolhida). Tabela <c>purchase_order_item</c>.</summary>
public sealed class PurchaseOrderItem
{
    public long Id { get; set; }
    public Guid PurchaseOrderId { get; set; }
    public long ProductVariantId { get; set; }
    public int Qty { get; set; }
    public decimal UnitPriceOrig { get; set; }
    public decimal UnitPriceBrl { get; set; }

    public PurchaseOrder Order { get; set; } = null!;
    public ProductVariant Variant { get; set; } = null!;
}

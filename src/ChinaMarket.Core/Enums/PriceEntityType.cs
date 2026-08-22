namespace ChinaMarket.Core.Enums;

/// <summary>Tipo de entidade referenciada por <c>price_history.entity_id</c>. Persistido como texto.</summary>
public enum PriceEntityType
{
    /// <summary>Preço de um <c>supplier_product</c>.</summary>
    SupplierProduct,

    /// <summary>Preço de um <c>marketplace_listing</c>.</summary>
    MarketplaceListing,
}

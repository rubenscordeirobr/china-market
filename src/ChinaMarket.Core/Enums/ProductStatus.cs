namespace ChinaMarket.Core.Enums;

/// <summary>Status de um produto de fornecedor. Persistido como texto.</summary>
public enum ProductStatus
{
    /// <summary>Anúncio ativo no fornecedor.</summary>
    Active,

    /// <summary>Anúncio removido ou despublicado.</summary>
    Inactive,

    /// <summary>Sem estoque no fornecedor.</summary>
    OutOfStock,
}

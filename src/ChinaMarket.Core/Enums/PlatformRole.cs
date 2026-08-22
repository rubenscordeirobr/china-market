namespace ChinaMarket.Core.Enums;

/// <summary>Papel da plataforma no fluxo de arbitragem. Persistido como texto.</summary>
public enum PlatformRole
{
    /// <summary>Fornecedor na China (origem da compra).</summary>
    Supplier,

    /// <summary>Marketplace brasileiro (destino da venda).</summary>
    Marketplace,
}

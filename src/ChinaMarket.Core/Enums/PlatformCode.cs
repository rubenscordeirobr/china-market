namespace ChinaMarket.Core.Enums;

/// <summary>
/// Plataformas suportadas. Os valores numéricos coincidem com os ids do seed da tabela <c>platform</c>.
/// Persistido como texto (<c>HasConversion&lt;string&gt;()</c>).
/// </summary>
public enum PlatformCode
{
    /// <summary>Rakumart (fornecedor, consolida frete da China).</summary>
    Rakumart = 1,

    /// <summary>AliExpress (fornecedor).</summary>
    AliExpress = 2,

    /// <summary>Mercado Livre (marketplace de venda).</summary>
    MercadoLivre = 3,

    /// <summary>Shopee (marketplace de venda).</summary>
    Shopee = 4,
}

namespace ChinaMarket.Core.Enums;

/// <summary>Tipo de anúncio no marketplace (afeta a comissão em <c>fee_rule</c>). Persistido como texto.</summary>
public enum ListingType
{
    /// <summary>Anúncio clássico (comissão menor, sem parcelamento grátis).</summary>
    Classico,

    /// <summary>Anúncio premium (comissão maior).</summary>
    Premium,

    /// <summary>Fulfillment (estoque no centro de distribuição do marketplace).</summary>
    Full,
}

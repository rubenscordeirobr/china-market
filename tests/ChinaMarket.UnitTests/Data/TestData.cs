using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.UnitTests.Data;

/// <summary>Builders mínimos para satisfazer FKs nas fixtures de dados (plataformas 1–4 vêm do seed).</summary>
internal static class TestData
{
    public static SupplierProduct NewSupplierProduct() => new()
    {
        PlatformId = 2, // AliExpress (seed)
        ExternalId = $"sp-{Guid.NewGuid():N}",
        Url = "https://pt.aliexpress.com/item/1.html",
        TitleRaw = "Fone TWS Bluetooth 5.3",
        TitleNormalized = "fone tws bluetooth 5.3",
        CurrentPriceOrig = 9.99m,
        Currency = Currency.USD,
    };

    public static MarketplaceListing NewMarketplaceListing() => new()
    {
        PlatformId = 3, // Mercado Livre (seed)
        ExternalId = $"ml-{Guid.NewGuid():N}",
        Url = "https://produto.mercadolivre.com.br/MLB-1",
        TitleRaw = "Fone De Ouvido Tws Bluetooth 5.3",
        TitleNormalized = "fone de ouvido tws bluetooth 5.3",
        CurrentPriceBrl = 59.90m,
    };

    public static AppUser NewUser() => new()
    {
        Id = Guid.NewGuid(),
        UserName = $"user-{Guid.NewGuid():N}",
        DisplayName = "Comprador de Teste",
    };

    public static Opportunity NewOpportunity(ProductMatch match) => new()
    {
        Match = match,
        CostUnitBrl = 60m,
        LandedCostBrl = 100m,
        SellPriceBrl = 199.90m,
        MarketplaceFeeBrl = 25m,
        NetMarginBrl = 74.90m,
        MarginPct = 74.90m,
    };
}

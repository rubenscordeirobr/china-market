using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Data.Seed;

/// <summary>Seed estático das 4 plataformas (ids fixos, aplicado via <c>HasData</c>).</summary>
public static class PlatformSeed
{
    public static readonly Platform[] Data =
    [
        new() { Id = 1, Code = PlatformCode.Rakumart,     BaseUrl = "https://www.rakumart.com.br",   Role = PlatformRole.Supplier },
        new() { Id = 2, Code = PlatformCode.AliExpress,   BaseUrl = "https://pt.aliexpress.com",     Role = PlatformRole.Supplier },
        new() { Id = 3, Code = PlatformCode.MercadoLivre, BaseUrl = "https://www.mercadolivre.com.br", Role = PlatformRole.Marketplace },
        new() { Id = 4, Code = PlatformCode.Shopee,       BaseUrl = "https://shopee.com.br",         Role = PlatformRole.Marketplace },
    ];
}

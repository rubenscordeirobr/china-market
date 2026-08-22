using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Plataforma de origem (fornecedor) ou destino (marketplace). Tabela <c>platform</c>.</summary>
public sealed class Platform
{
    public short Id { get; set; }
    public PlatformCode Code { get; set; }
    public string BaseUrl { get; set; } = null!;
    public PlatformRole Role { get; set; }

    public ICollection<Seller> Sellers { get; set; } = [];
    public ICollection<SupplierProduct> SupplierProducts { get; set; } = [];
    public ICollection<MarketplaceListing> MarketplaceListings { get; set; } = [];
}

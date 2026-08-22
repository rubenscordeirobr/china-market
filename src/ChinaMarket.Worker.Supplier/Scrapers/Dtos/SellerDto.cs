namespace ChinaMarket.Worker.Supplier.Scrapers.Dtos;

/// <summary>Vendedor/loja no site do fornecedor.</summary>
/// <param name="ExternalId">Id da loja no site (chave de upsert com <c>platform_id</c>).</param>
/// <param name="Name">Nome exibido.</param>
/// <param name="Rating">Nota (escala do site).</param>
/// <param name="ReviewsCount">Quantidade de avaliações.</param>
/// <param name="SalesCount">Quantidade de vendas.</param>
public sealed record SellerDto(
    string ExternalId,
    string? Name,
    decimal? Rating,
    int? ReviewsCount,
    int? SalesCount);

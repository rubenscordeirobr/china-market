namespace ChinaMarket.Worker.Supplier.Scrapers.Dtos;

/// <summary>Card de resultado de busca (listagem) — o suficiente para decidir visitar o produto.</summary>
/// <param name="ExternalId">Id do produto extraído do link/JSON.</param>
/// <param name="Url">URL absoluta da página do produto.</param>
/// <param name="Title">Título do card.</param>
/// <param name="Price">Preço exibido no card.</param>
/// <param name="ImageUrl">Thumbnail.</param>
public sealed record ListingCard(
    string ExternalId,
    string Url,
    string? Title,
    decimal? Price,
    string? ImageUrl);

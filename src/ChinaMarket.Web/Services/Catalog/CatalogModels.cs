using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Web.Services.Catalog;

/// <summary>Filtro da listagem do catálogo (spec 01-06). Todos os campos são opcionais.</summary>
public sealed record CatalogFilter(
    PlatformCode? Platform = null, int? CategoryId = null, CategoryGroup? Group = null, ProductStatus? Status = null,
    string? Text = null, decimal? MinPriceBrl = null, decimal? MaxPriceBrl = null, int? MaxMoq = null,
    bool OnlyWithWeight = false, DateTimeOffset? ScrapedAfter = null);

/// <summary>Linha do grid do catálogo — projeção, componentes nunca guardam entidades (§1.3).</summary>
/// <param name="PriceBrl">Preço convertido com a cotação atual; 0 quando não há cotação (UI mostra "—").</param>
/// <param name="PriceChange7dPct">Variação % vs. 7 dias atrás (nulo se sem histórico).</param>
public sealed record SupplierProductRow(
    long Id, PlatformCode Platform, string? Category, string Title, string? ImageUrl, string Url,
    decimal PriceOrig, Currency Currency, decimal? PriceBrl, int Moq, decimal? WeightKg, int VariantCount,
    string? SellerName, decimal? SellerRating, ProductStatus Status, DateTimeOffset? LastScrapedAt,
    decimal? PriceChange7dPct);

/// <summary>Detalhe de um produto do catálogo (<c>/catalogo/{id}</c>).</summary>
public sealed record SupplierProductDetail(
    long Id, PlatformCode Platform, string? Category, string Title, string TitleNormalized, string Url, IReadOnlyList<string> Images,
    decimal PriceOrig, Currency Currency, int Moq, decimal? WeightKg, decimal? ShippingEstimateBrl, ProductStatus Status,
    JsonElement Attributes, SellerInfo? Seller, IReadOnlyList<VariantRow> Variants, DateTimeOffset? LastScrapedAt);

/// <summary>Variação (cor/modelo) do produto — <c>Options</c> já achatado para exibição em chips.</summary>
public sealed record VariantRow(long Id, string? Sku, IReadOnlyDictionary<string, string> Options, decimal? PriceOrig, int? Stock, string? SelectorHint);

/// <summary>Ficha do vendedor (aba Vendedor do detalhe).</summary>
public sealed record SellerInfo(long Id, string ExternalId, string? Name, decimal? Rating, int ReviewsCount, int SalesCount, decimal? Score);

/// <summary>Ponto agregado do histórico de preço (<c>time_bucket</c> do Timescale). Aliases do SQL batem com estes nomes.</summary>
public sealed record PricePoint(DateTimeOffset Bucket, decimal Min, decimal Avg, decimal Max, decimal? AvgBrl, int Samples);

/// <summary>Opção de categoria para o filtro do grid.</summary>
public sealed record CategoryOption(int Id, string Name, CategoryGroup Group);

/// <summary>Resumo da última varredura para o card da Home (spec 01-06 §6).</summary>
public sealed record LastScrapeSummary(int ProductCount, DateTimeOffset? LastScrapedAt);

/// <summary>Página de resultados server-side.</summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total);

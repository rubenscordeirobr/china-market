using System.Text.Json.Nodes;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Worker.Supplier.Scrapers.Dtos;

/// <summary>
/// Produto de fornecedor raspado (Rakumart 01-03 / AliExpress 01-04), pronto para o
/// <c>SupplierUpsertService</c>. Imutável — tudo que a página mostrou em uma captura.
/// </summary>
/// <param name="Platform">Plataforma de origem.</param>
/// <param name="ExternalId">Id do produto no site (chave de upsert com <c>platform_id</c>).</param>
/// <param name="Url">URL absoluta da página do produto.</param>
/// <param name="Title">Título cru como exibido.</param>
/// <param name="Currency">Moeda dos preços (decisão em <c>RakumartOptions.DefaultCurrency</c>).</param>
/// <param name="Price">Menor preço da faixa de MOQ (preço "de entrada").</param>
/// <param name="PriceTiers">Faixas por quantidade: [(minQty 2, 12.50), (minQty 50, 11.80)].</param>
/// <param name="Moq">Pedido mínimo (fallback: menor <c>MinQty</c> dos tiers, senão 1).</param>
/// <param name="WeightKg">Peso unitário em kg (essencial para frete §2.3); <c>null</c> preserva o anterior.</param>
/// <param name="ImageUrl">Imagem principal.</param>
/// <param name="Images">Galeria completa (vai para <c>attributes.images</c>).</param>
/// <param name="Variants">Variações/SKUs com preço e estoque.</param>
/// <param name="Seller">Vendedor/loja (opcional).</param>
/// <param name="SoldCount">Unidades vendidas exibidas.</param>
/// <param name="ShippingEstimateBrl">Estimativa de frete internacional exibida pelo site.</param>
/// <param name="InStock">Falso quando a página exibe "Esgotado".</param>
/// <param name="Attributes">Metadados da captura (source, selectorsVersion, priceNote…).</param>
/// <param name="CapturedAt">Instante da captura (UTC).</param>
public sealed record SupplierProductDto(
    PlatformCode Platform,
    string ExternalId,
    string Url,
    string Title,
    Currency Currency,
    decimal Price,
    IReadOnlyList<PriceTierDto> PriceTiers,
    int Moq,
    decimal? WeightKg,
    string? ImageUrl,
    IReadOnlyList<string> Images,
    IReadOnlyList<VariantDto> Variants,
    SellerDto? Seller,
    int? SoldCount,
    decimal? ShippingEstimateBrl,
    bool InStock,
    JsonObject Attributes,
    DateTimeOffset CapturedAt)
{
    /// <summary>
    /// Opção "Enviar de" selecionada na captura (AliExpress, spec 01-04); <c>null</c> em sites sem
    /// o conceito (Rakumart). "Brasil" dispensa Remessa Conforme — a fase 02 lê
    /// <c>attributes.shipsFrom</c> no cálculo de imposto (§2.3).
    /// </summary>
    public string? ShipsFrom { get; init; }

    /// <summary>Opções de "Enviar de" disponíveis na página (vazio quando não há o seletor).</summary>
    public IReadOnlyList<string> ShipsFromOptions { get; init; } = [];
}

/// <summary>Faixa de preço por quantidade ("a partir de N peças → preço").</summary>
/// <param name="MinQty">Quantidade mínima da faixa.</param>
/// <param name="Price">Preço unitário na faixa.</param>
public sealed record PriceTierDto(int MinQty, decimal Price);

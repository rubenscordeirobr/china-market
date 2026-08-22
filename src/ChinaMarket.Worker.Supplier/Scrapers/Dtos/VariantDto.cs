namespace ChinaMarket.Worker.Supplier.Scrapers.Dtos;

/// <summary>Variação (SKU) de um produto de fornecedor.</summary>
/// <param name="Sku">Identificador estável da variação no site.</param>
/// <param name="Options">Opções nomeadas (ex.: Cor=Preto, Tamanho=M).</param>
/// <param name="Price">Preço da variação; <c>null</c> → usa o preço do produto.</param>
/// <param name="Stock">Estoque exibido; <c>null</c> preserva o anterior.</param>
/// <param name="SelectorHint">
/// Texto <b>estável</b> para a fase 05 reencontrar a variação (ex.: <c>"Cor=Preto;Tamanho=M"</c>) —
/// nunca um seletor CSS.
/// </param>
/// <param name="ImageUrl">Imagem específica da variação.</param>
public sealed record VariantDto(
    string Sku,
    IReadOnlyDictionary<string, string> Options,
    decimal? Price,
    int? Stock,
    string? SelectorHint,
    string? ImageUrl);

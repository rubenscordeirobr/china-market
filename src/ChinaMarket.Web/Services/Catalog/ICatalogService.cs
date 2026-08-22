using ChinaMarket.Core.Enums;

namespace ChinaMarket.Web.Services.Catalog;

/// <summary>
/// Serviço de aplicação do Catálogo de Fornecedores (spec 01-06). Interface extraída para os
/// testes bUnit substituírem por fake — componentes injetam a interface, nunca o <c>AppDbContext</c>.
/// </summary>
public interface ICatalogService
{
    /// <summary>Lista paginada/ordenada server-side de <c>supplier_product</c> com filtros do grid.</summary>
    public Task<PagedResult<SupplierProductRow>> SearchAsync(CatalogFilter filter, int page, int pageSize, string? sortBy, bool descending, CancellationToken ct = default);

    /// <summary>Detalhe completo (variações, vendedor, atributos, imagens); nulo se não existir.</summary>
    public Task<SupplierProductDetail?> GetDetailAsync(long id, CancellationToken ct = default);

    /// <summary>Série agregada por <c>time_bucket</c> (Timescale). Reutilizada pela fase 04 (Detalhe do produto).</summary>
    public Task<IReadOnlyList<PricePoint>> GetPriceHistoryAsync(PriceEntityType type, long entityId, int days, CancellationToken ct = default);

    /// <summary>Categorias monitoradas ordenadas por nome (filtro do grid).</summary>
    public Task<IReadOnlyList<CategoryOption>> GetCategoriesAsync(CancellationToken ct = default);

    /// <summary>Contagem de produtos e <c>max(last_scraped_at)</c> para o card "Última varredura" da Home.</summary>
    public Task<LastScrapeSummary> GetLastScrapeSummaryAsync(CancellationToken ct = default);
}

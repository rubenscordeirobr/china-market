using System.Text.Json;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Text;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Services.Catalog;

/// <summary>
/// Implementação do catálogo sobre <see cref="IDbContextFactory{TContext}"/> (§1.3): contexto curto
/// por método, <c>AsNoTracking</c> e projeção para records. O preço em BRL é calculado na própria
/// query com a cotação atual do Redis (<see cref="IFxRateProvider"/>) — sem coluna redundante; sem
/// cotação, <c>PriceBrl</c> sai 0 e a UI mostra "—" (nunca mente um preço).
/// </summary>
public sealed class CatalogService(IDbContextFactory<AppDbContext> factory, IFxRateProvider fx) : ICatalogService
{
    /// <inheritdoc />
    public async Task<PagedResult<SupplierProductRow>> SearchAsync(CatalogFilter filter, int page, int pageSize, string? sortBy, bool descending, CancellationToken ct = default)
    {
        // Cotações ANTES da query (nenhum I/O de câmbio dentro do SQL — 1 SELECT página + 1 COUNT)
        var usd = await SafeRateAsync(Currency.USD, ct);
        var cny = await SafeRateAsync(Currency.CNY, ct);

        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.SupplierProducts.AsNoTracking().AsQueryable();
        if (filter.Platform is { } p)
            q = q.Where(x => x.Platform.Code == p);
        if (filter.CategoryId is { } c)
            q = q.Where(x => x.CategoryId == c);
        if (filter.Group is { } g)
            q = q.Where(x => x.Category != null && x.Category.Group == g);
        if (filter.Status is { } s)
            q = q.Where(x => x.Status == s);
        if (filter.MaxMoq is { } m)
            q = q.Where(x => x.Moq <= m);
        if (filter.OnlyWithWeight)
            q = q.Where(x => x.WeightKg != null);
        if (filter.ScrapedAfter is { } a)
            q = q.Where(x => x.LastScrapedAt >= a);
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var pattern = $"%{TitleNormalizerLite.Normalize(filter.Text)}%";
            q = q.Where(x => EF.Functions.ILike(x.TitleNormalized, pattern) || x.ExternalId == filter.Text);
        }

        // Δ7d: último preço de ≥7 dias atrás via subquery correlacionada — barata com o índice
        // (entity_type, entity_id, captured_at desc) + LIMIT 1 (riscos do spec 01-06).
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7);
        var projected = q.Select(x => new
        {
            x,
            PriceBrl = x.Currency == Currency.BRL ? x.CurrentPriceOrig
                : x.Currency == Currency.USD ? x.CurrentPriceOrig * usd
                : x.CurrentPriceOrig * cny,
            VariantCount = x.Variants.Count,
            Old = db.PriceHistory
                .Where(h => h.EntityType == PriceEntityType.SupplierProduct && h.EntityId == x.Id && h.CapturedAt <= cutoff)
                .OrderByDescending(h => h.CapturedAt)
                .Select(h => (decimal?)h.Price)
                .FirstOrDefault(),
        });
        if (filter.MinPriceBrl is { } min)
            projected = projected.Where(r => r.PriceBrl >= min);
        if (filter.MaxPriceBrl is { } max)
            projected = projected.Where(r => r.PriceBrl <= max);

        // Ordenação server-side pelos nomes que o grid expõe em SortDefinition.SortBy (MudBlazor 8)
        projected = (sortBy, descending) switch
        {
            ("PriceBrl", false) => projected.OrderBy(r => r.PriceBrl),
            ("PriceBrl", true) => projected.OrderByDescending(r => r.PriceBrl),
            ("Title", false) => projected.OrderBy(r => r.x.TitleRaw),
            ("Title", true) => projected.OrderByDescending(r => r.x.TitleRaw),
            ("Moq", false) => projected.OrderBy(r => r.x.Moq),
            ("Moq", true) => projected.OrderByDescending(r => r.x.Moq),
            ("LastScrapedAt", false) => projected.OrderBy(r => r.x.LastScrapedAt),
            _ => projected.OrderByDescending(r => r.x.LastScrapedAt),
        };

        var total = await projected.CountAsync(ct);
        var rows = await projected.Skip(page * pageSize).Take(pageSize).Select(r => new SupplierProductRow(
            r.x.Id, r.x.Platform.Code, r.x.Category != null ? r.x.Category.Name : null, r.x.TitleRaw, r.x.ImageUrl, r.x.Url,
            r.x.CurrentPriceOrig, r.x.Currency, r.PriceBrl, r.x.Moq, r.x.WeightKg, r.VariantCount,
            r.x.Seller != null ? r.x.Seller.Name : null, r.x.Seller != null ? r.x.Seller.Rating : null,
            r.x.Status, r.x.LastScrapedAt,
            r.Old == null || r.Old == 0 ? null : (decimal?)decimal.Round((r.x.CurrentPriceOrig - r.Old.Value) / r.Old.Value * 100m, 1)))
            .ToListAsync(ct);
        return new PagedResult<SupplierProductRow>(rows, total);
    }

    /// <inheritdoc />
    public async Task<SupplierProductDetail?> GetDetailAsync(long id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var raw = await db.SupplierProducts.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.Id,
                Platform = x.Platform.Code,
                Category = x.Category != null ? x.Category.Name : null,
                x.TitleRaw,
                x.TitleNormalized,
                x.Url,
                x.Attributes,
                x.CurrentPriceOrig,
                x.Currency,
                x.Moq,
                x.WeightKg,
                x.ShippingEstimateBrl,
                x.Status,
                x.LastScrapedAt,
                Seller = x.Seller == null
                    ? null
                    : new SellerInfo(x.Seller.Id, x.Seller.ExternalId, x.Seller.Name, x.Seller.Rating, x.Seller.ReviewsCount, x.Seller.SalesCount, x.Seller.Score),
                Variants = x.Variants.OrderBy(v => v.Id)
                    .Select(v => new { v.Id, v.Sku, v.Options, v.PriceOrig, v.Stock, v.SelectorHint }).ToList(),
            })
            .FirstOrDefaultAsync(ct);
        if (raw is null)
            return null;

        // Pós-processamento em memória do jsonb (imagens/opções) — JsonElement clonado para
        // desacoplar do JsonDocument materializado pelo EF.
        var attributes = raw.Attributes.RootElement.Clone();
        var images = attributes.ValueKind == JsonValueKind.Object
                     && attributes.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array
            ? imgs.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToList()
            : [];
        var variants = raw.Variants.Select(v => new VariantRow(v.Id, v.Sku, FlattenOptions(v.Options.RootElement), v.PriceOrig, v.Stock, v.SelectorHint)).ToList();
        return new SupplierProductDetail(
            raw.Id, raw.Platform, raw.Category, raw.TitleRaw, raw.TitleNormalized, raw.Url, images,
            raw.CurrentPriceOrig, raw.Currency, raw.Moq, raw.WeightKg, raw.ShippingEstimateBrl, raw.Status,
            attributes, raw.Seller, variants, raw.LastScrapedAt);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PricePoint>> GetPriceHistoryAsync(PriceEntityType type, long entityId, int days, CancellationToken ct = default)
    {
        // Buckets por período: 7d → 1 h; 30/90d → 6 h; acima → 1 dia. Os aliases batem com as
        // propriedades do record PricePoint APÓS a convenção snake_case do contexto
        // (UseSnakeCaseNamingConvention também se aplica a tipos não mapeados do SqlQuery).
        var bucket = days <= 14 ? "1 hour" : days <= 90 ? "6 hours" : "1 day";
        var entityType = type.ToString();
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<PricePoint>($"""
            SELECT time_bucket({bucket}::interval, captured_at) AS "bucket",
                   min(price) AS "min", avg(price) AS "avg", max(price) AS "max",
                   avg(price_brl) AS "avg_brl", count(*)::int AS "samples"
            FROM price_history
            WHERE entity_type = {entityType} AND entity_id = {entityId}
              AND captured_at >= now() - make_interval(days => {days})
            GROUP BY 1 ORDER BY 1
            """).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CategoryOption>> GetCategoriesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Categories.AsNoTracking().OrderBy(c => c.Name)
            .Select(c => new CategoryOption(c.Id, c.Name, c.Group))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<LastScrapeSummary> GetLastScrapeSummaryAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var summary = await db.SupplierProducts.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Last = g.Max(x => x.LastScrapedAt) })
            .FirstOrDefaultAsync(ct);
        return new LastScrapeSummary(summary?.Count ?? 0, summary?.Last);
    }

    /// <summary>Opções ("cor": "preto") do jsonb da variação como dicionário de exibição.</summary>
    private static Dictionary<string, string> FlattenOptions(JsonElement options)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (options.ValueKind != JsonValueKind.Object)
            return dict;
        foreach (var prop in options.EnumerateObject())
            dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString()! : prop.Value.GetRawText();
        return dict;
    }

    /// <summary>Cotação atual moeda→BRL; 0 quando indisponível (a UI exibe "—", nunca um preço falso).</summary>
    private async Task<decimal> SafeRateAsync(Currency currency, CancellationToken ct)
    {
        try
        {
            return (await fx.GetAsync(currency, ct)).Rate;
        }
        catch (FxRateUnavailableException)
        {
            return 0m;
        }
    }
}

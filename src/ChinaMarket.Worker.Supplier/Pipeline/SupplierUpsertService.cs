using System.Text.Json;
using System.Text.Json.Nodes;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Text;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Worker.Supplier.Pipeline;

/// <summary>
/// Persistência dos produtos raspados (compartilhado Rakumart 01-03 / AliExpress 01-04):
/// transação com upsert de <c>seller</c> e <c>supplier_product</c> por
/// <c>(platform_id, external_id)</c>, variantes por <c>sku</c> (ausentes → <c>stock=0</c>,
/// nunca deletadas — <c>purchase_order_item</c> referencia) e uma linha de
/// <c>price_history</c> a cada captura, com <c>price_brl</c> via <see cref="IFxRateProvider"/>.
/// </summary>
public sealed class SupplierUpsertService(
    IDbContextFactory<AppDbContext> factory,
    IFxRateProvider fx,
    TimeProvider clock,
    ILogger<SupplierUpsertService> log)
{
    /// <summary>Upserta o produto e registra a captura; devolve o id do <c>supplier_product</c>.</summary>
    public async Task<long> UpsertAsync(SupplierProductDto d, int? categoryId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // EnableRetryOnFailure exige a transação dentro da execution strategy
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var platformId = await db.Platforms.Where(p => p.Code == d.Platform).Select(p => p.Id).FirstAsync(ct);

            long? sellerId = null;
            if (d.Seller is { } s)
            {
                var seller = await db.Sellers
                        .FirstOrDefaultAsync(x => x.PlatformId == platformId && x.ExternalId == s.ExternalId, ct)
                    ?? db.Sellers.Add(new Seller { PlatformId = platformId, ExternalId = s.ExternalId }).Entity;
                seller.Name = s.Name ?? seller.Name;
                seller.Rating = s.Rating ?? seller.Rating;
                seller.ReviewsCount = s.ReviewsCount ?? seller.ReviewsCount;
                seller.SalesCount = s.SalesCount ?? seller.SalesCount;
                seller.UpdatedAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
                sellerId = seller.Id;
            }

            var p = await db.SupplierProducts.Include(x => x.Variants)
                    .FirstOrDefaultAsync(x => x.PlatformId == platformId && x.ExternalId == d.ExternalId, ct)
                ?? db.SupplierProducts.Add(new SupplierProduct
                {
                    PlatformId = platformId,
                    ExternalId = d.ExternalId,
                    Url = d.Url,
                    TitleRaw = d.Title,
                    TitleNormalized = string.Empty,
                    Currency = d.Currency,
                }).Entity;

            p.Url = d.Url;
            p.TitleRaw = d.Title;
            p.TitleNormalized = TitleNormalizerLite.Normalize(d.Title);
            p.CategoryId = categoryId ?? p.CategoryId;
            p.SellerId = sellerId ?? p.SellerId;
            p.Moq = d.Moq;
            p.CurrentPriceOrig = d.Price;
            p.Currency = d.Currency;
            p.WeightKg = d.WeightKg ?? p.WeightKg;
            p.ShippingEstimateBrl = d.ShippingEstimateBrl ?? p.ShippingEstimateBrl;
            p.ImageUrl = d.ImageUrl ?? p.ImageUrl;
            p.Status = d.InStock ? ProductStatus.Active : ProductStatus.OutOfStock;
            p.LastScrapedAt = d.CapturedAt.ToUniversalTime();
            p.Attributes = MergeAttributes(p.Attributes, d.Attributes, d.PriceTiers, d.Images);
            await db.SaveChangesAsync(ct);

            // Variantes: upsert por sku; ausentes viram stock=0 (não deletamos — purchase_order_item referencia)
            foreach (var v in d.Variants)
            {
                var pv = p.Variants.FirstOrDefault(x => x.Sku == v.Sku)
                    ?? db.ProductVariants.Add(new ProductVariant { SupplierProductId = p.Id, Sku = v.Sku }).Entity;
                pv.Options = JsonSerializer.SerializeToDocument(v.Options, JsonOptions);
                pv.PriceOrig = v.Price ?? d.Price;
                pv.Stock = v.Stock ?? pv.Stock;
                pv.SelectorHint = v.SelectorHint;
            }

            foreach (var gone in p.Variants.Where(x => d.Variants.All(v => v.Sku != x.Sku)))
                gone.Stock = 0;

            // price_history a cada captura (§2.2); sem câmbio fresco → price_brl = price + warning
            var rate = d.Currency == Currency.BRL ? null : await SafeFxAsync(d.Currency, ct);
            db.PriceHistory.Add(new PriceHistory
            {
                EntityType = PriceEntityType.SupplierProduct,
                EntityId = p.Id,
                Price = d.Price,
                Currency = d.Currency,
                PriceBrl = rate is null ? d.Price : decimal.Round(d.Price * rate.Rate, 2),
                FxRate = rate?.Rate,
                SoldCount = d.SoldCount,
                CapturedAt = d.CapturedAt.ToUniversalTime(),
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return p.Id;
        });
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    /// <summary>Mescla os attributes existentes com os da captura + <c>priceTiers[]</c> e <c>images[]</c> (jsonb).</summary>
    private static JsonDocument MergeAttributes(
        JsonDocument existing, JsonObject captured, IReadOnlyList<PriceTierDto> tiers, IReadOnlyList<string> images)
    {
        var root = JsonNode.Parse(existing.RootElement.GetRawText()) as JsonObject ?? [];
        foreach (var (key, value) in captured)
            root[key] = value?.DeepClone();
        root["priceTiers"] = new JsonArray(tiers
            .Select(t => (JsonNode)new JsonObject { ["minQty"] = t.MinQty, ["price"] = t.Price })
            .ToArray());
        root["images"] = new JsonArray(images.Select(i => (JsonNode)i).ToArray());
        return JsonDocument.Parse(root.ToJsonString());
    }

    private async Task<FxRateSnapshot?> SafeFxAsync(Currency currency, CancellationToken ct)
    {
        try
        {
            return await fx.GetAsync(currency, ct);
        }
        catch (FxRateUnavailableException ex)
        {
            log.LogWarning(ex, "Sem câmbio fresco para {Currency}; price_brl = price", currency);
            return null;
        }
    }
}

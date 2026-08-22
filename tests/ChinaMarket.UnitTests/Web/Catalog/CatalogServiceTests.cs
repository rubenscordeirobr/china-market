using System.Collections.Concurrent;
using System.Text.Json;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.UnitTests.Web;
using ChinaMarket.Web.Services.Catalog;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Web.Catalog;

/// <summary>
/// Testes do <c>CatalogService</c> contra Timescale real (Testcontainers — SQLite proibido):
/// seed de 50 produtos (25 Rakumart CNY + 25 AliExpress BRL) + histórico sintético.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class CatalogServiceTests(PostgresFixture pg) : IAsyncLifetime
{
    private const long BucketEntityId = 999_999;
    private string _cs = null!;

    public async Task InitializeAsync()
    {
        _cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "catalog_service_tests");
        await using var db = NewDb();
        await db.Database.MigrateAsync();
        await SeedOnceAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Search_pagina_ordena_por_LastScrapedAt_desc_e_executa_apenas_2_comandos()
    {
        var commands = new ConcurrentBag<string>();
        var service = NewService(cny: 0.75m, usd: 5.0m, log: commands.Add);

        var result = await service.SearchAsync(new CatalogFilter(), page: 0, pageSize: 25, sortBy: null, descending: true, CancellationToken.None);

        result.Total.Should().Be(50);
        result.Items.Should().HaveCount(25);
        result.Items.Should().BeInDescendingOrder(r => r.LastScrapedAt);
        // 1 COUNT + 1 SELECT de página — sem N+1 (critério 1 do spec 01-06)
        commands.Should().HaveCount(2);
    }

    [Fact]
    public async Task Search_filtra_por_plataforma_e_texto_com_ILike()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        var result = await service.SearchAsync(
            new CatalogFilter(Platform: PlatformCode.Rakumart, Text: "TWS"), 0, 50, null, true, CancellationToken.None);

        result.Total.Should().Be(12);   // i pares de 2..24
        result.Items.Should().OnlyContain(r => r.Platform == PlatformCode.Rakumart);
        result.Items.Should().OnlyContain(r => r.Title.Contains("TWS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Search_calcula_PriceBrl_com_cambio_e_zera_sem_cotacao()
    {
        var withFx = NewService(cny: 0.75m, usd: 5.0m);
        var product = (await withFx.SearchAsync(new CatalogFilter(Text: "ext-2"), 0, 10, null, true, CancellationToken.None))
            .Items.Single();
        product.PriceOrig.Should().Be(2m);
        product.Currency.Should().Be(Currency.CNY);
        product.PriceBrl.Should().Be(1.5m);   // 2,00 CNY × 0,75

        var withoutFx = NewService(cny: null, usd: null);
        var noRate = (await withoutFx.SearchAsync(new CatalogFilter(Text: "ext-2"), 0, 10, null, true, CancellationToken.None))
            .Items.Single();
        noRate.PriceBrl.Should().Be(0m);   // UI mostra "—" (nunca mente um preço)
    }

    [Fact]
    public async Task Search_calcula_variacao_7d_pelo_price_history()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        // ext-10: preço há 8 dias = 10, atual = 12 → +20,0 %
        var delta = (await service.SearchAsync(new CatalogFilter(Text: "ext-10"), 0, 10, null, true, CancellationToken.None))
            .Items.Single();
        delta.PriceChange7dPct.Should().Be(20.0m);

        // ext-11: sem histórico antigo → nulo (chip ausente)
        var noHistory = (await service.SearchAsync(new CatalogFilter(Text: "ext-11"), 0, 10, null, true, CancellationToken.None))
            .Items.Single();
        noHistory.PriceChange7dPct.Should().BeNull();
    }

    [Fact]
    public async Task Search_ordena_por_PriceBrl_convertido_comparavel_entre_moedas()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        var result = await service.SearchAsync(new CatalogFilter(), 0, 50, "PriceBrl", false, CancellationToken.None);

        result.Items.Should().HaveCount(50);
        result.Items.Select(r => r.PriceBrl).Should().BeInAscendingOrder();
        // CNY convertido intercalado com BRL: o menor absoluto é 1,00 CNY × 0,75
        result.Items[0].PriceBrl.Should().Be(0.75m);
    }

    [Fact]
    public async Task GetPriceHistory_agrega_por_time_bucket_6h_e_1h()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        var days30 = await service.GetPriceHistoryAsync(PriceEntityType.SupplierProduct, BucketEntityId, 30, CancellationToken.None);
        days30.Should().NotBeEmpty();
        days30.Count.Should().BeLessThanOrEqualTo(121);   // ≤ ~120 buckets de 6 h em 30 d
        days30.Sum(p => p.Samples).Should().Be(500);
        days30.Should().OnlyContain(p => p.Min <= p.Avg && p.Avg <= p.Max);
        days30.Should().OnlyContain(p => p.Bucket.UtcDateTime.Minute == 0 && p.Bucket.UtcDateTime.Hour % 6 == 0);
        days30.Should().BeInAscendingOrder(p => p.Bucket);
        days30.Should().OnlyContain(p => p.AvgBrl != null);

        var days7 = await service.GetPriceHistoryAsync(PriceEntityType.SupplierProduct, BucketEntityId, 7, CancellationToken.None);
        days7.Should().NotBeEmpty();
        days7.Should().OnlyContain(p => p.Bucket.UtcDateTime.Minute == 0);   // buckets de 1 h
        days7.Sum(p => p.Samples).Should().BeLessThan(500);
    }

    [Fact]
    public async Task GetDetail_inclui_variantes_imagens_e_vendedor()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        var id = await FindIdAsync("ext-5");
        var detail = await service.GetDetailAsync(id, CancellationToken.None);

        detail.Should().NotBeNull();
        detail!.Variants.Should().HaveCount(2);
        detail.Variants[0].Options.Should().ContainKey("cor");
        detail.Images.Should().HaveCount(2);
        detail.Seller.Should().NotBeNull();
        detail.Seller!.Name.Should().Be("Loja Teste");
        detail.Attributes.TryGetProperty("priceTiers", out _).Should().BeTrue();

        (await service.GetDetailAsync(-1, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetCategories_e_LastScrapeSummary_refletem_o_seed()
    {
        var service = NewService(cny: 0.75m, usd: 5.0m);

        var categories = await service.GetCategoriesAsync(CancellationToken.None);
        categories.Should().HaveCount(10);   // seed do 00-03
        categories.Should().BeInAscendingOrder(c => c.Name);

        var summary = await service.GetLastScrapeSummaryAsync(CancellationToken.None);
        summary.ProductCount.Should().Be(50);
        summary.LastScrapedAt.Should().NotBeNull();
    }

    // ---------- infra ----------

    private AppDbContext NewDb(Action<string>? log = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_cs, n => n.UseVector())
            .UseSnakeCaseNamingConvention();
        if (log is not null)
            builder.LogTo(log, [RelationalEventId.CommandExecuted]);
        return new AppDbContext(builder.Options);
    }

    private CatalogService NewService(decimal? cny, decimal? usd, Action<string>? log = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_cs, n => n.UseVector())
            .UseSnakeCaseNamingConvention();
        if (log is not null)
            builder.LogTo(log, [RelationalEventId.CommandExecuted]);
        var rates = new Dictionary<Currency, decimal>();
        if (cny is { } c)
            rates[Currency.CNY] = c;
        if (usd is { } u)
            rates[Currency.USD] = u;
        return new CatalogService(new TestDbContextFactory(builder.Options), new FakeFxRateProvider(rates.Count == 0 ? null : rates));
    }

    private async Task<long> FindIdAsync(string externalId)
    {
        await using var db = NewDb();
        return await db.SupplierProducts.AsNoTracking().Where(x => x.ExternalId == externalId).Select(x => x.Id).SingleAsync();
    }

    private static async Task SeedOnceAsync(AppDbContext db)
    {
        if (await db.SupplierProducts.AnyAsync())
            return;

        var now = DateTimeOffset.UtcNow;
        var seller = new Seller { PlatformId = 1, ExternalId = "seller-1", Name = "Loja Teste", Rating = 4.5m, ReviewsCount = 100, SalesCount = 500 };
        db.Sellers.Add(seller);

        for (var i = 1; i <= 50; i++)
        {
            var rakumart = i <= 25;
            var title = rakumart
                ? (i % 2 == 0 ? $"Fone TWS {i}" : $"Carregador Turbo {i}")
                : $"Produto BR {i}";
            var product = new SupplierProduct
            {
                PlatformId = (short)(rakumart ? 1 : 2),
                CategoryId = 1,
                Seller = rakumart ? seller : null,
                ExternalId = $"ext-{i}",
                Url = $"https://example.test/item/{i}",
                TitleRaw = title,
                TitleNormalized = title.ToLowerInvariant(),
                CurrentPriceOrig = i == 10 ? 12m : i,
                Currency = rakumart ? Currency.CNY : Currency.BRL,
                Moq = i,
                Status = ProductStatus.Active,
                LastScrapedAt = now.AddMinutes(-i),
            };
            if (i == 5)
            {
                product.Attributes = JsonDocument.Parse(
                    """{"images":["https://img.test/1.jpg","https://img.test/2.jpg"],"priceTiers":[{"minQty":2,"price":9.5}],"marca":"Acme"}""");
                product.Variants =
                [
                    new ProductVariant { Sku = "sku-5a", Options = JsonDocument.Parse("""{"cor":"preto"}"""), PriceOrig = 5m, Stock = 10 },
                    new ProductVariant { Sku = "sku-5b", Options = JsonDocument.Parse("""{"cor":"branco"}"""), PriceOrig = 5.5m, Stock = 3 },
                ];
            }
            db.SupplierProducts.Add(product);
        }
        await db.SaveChangesAsync();

        // Δ7d do ext-10: preço 10 há 8 dias (dentro da janela não comprimida — chunks > 30 d são append-only)
        var deltaId = await db.SupplierProducts.Where(x => x.ExternalId == "ext-10").Select(x => x.Id).SingleAsync();
        db.PriceHistory.Add(new PriceHistory
        {
            EntityType = PriceEntityType.SupplierProduct,
            EntityId = deltaId,
            Price = 10m,
            Currency = Currency.CNY,
            PriceBrl = 7.5m,
            CapturedAt = now.AddDays(-8),
        });

        // 500 pontos em ~29,5 dias para o teste de time_bucket (espaçados a cada 85 min)
        for (var i = 0; i < 500; i++)
        {
            var price = 10m + i % 5;
            db.PriceHistory.Add(new PriceHistory
            {
                EntityType = PriceEntityType.SupplierProduct,
                EntityId = BucketEntityId,
                Price = price,
                Currency = Currency.CNY,
                PriceBrl = price * 0.75m,
                CapturedAt = now.AddMinutes(-(4 + i * 85)),
            });
        }
        await db.SaveChangesAsync();
    }
}

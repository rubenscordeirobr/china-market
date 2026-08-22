using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Pgvector.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChinaMarket.ScraperTests.Rakumart;

/// <summary>Postgres efêmero (timescaledb-ha:pg17, migrado) para os testes do upsert.</summary>
public sealed class SupplierUpsertFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder()
        .WithImage("timescale/timescaledb-ha:pg17")
        .WithDatabase("chinamarket_upsert")
        .WithUsername("test")
        .WithPassword("test")
        .WithCommand("-c", "shared_preload_libraries=timescaledb")
        .Build();

    /// <summary>Factory de contexto sobre o container.</summary>
    public IDbContextFactory<AppDbContext> DbFactory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        DbFactory = new TestDbContextFactory(_pg.GetConnectionString());
        await using var db = await DbFactory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await _pg.DisposeAsync();

    private sealed class TestDbContextFactory(string cs) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector())
            .UseSnakeCaseNamingConvention()
            .Options);
    }
}

/// <summary>Collection do fixture de upsert.</summary>
[CollectionDefinition(Name)]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit para collection definitions.")]
public sealed class SupplierUpsertCollection : ICollectionFixture<SupplierUpsertFixture>
{
    public const string Name = "supplier-upsert";
}

/// <summary>Logger mínimo que captura entradas (para asserir o warning de câmbio indisponível).</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception)));
}

[Trait("Category", "Data")]
[Collection(SupplierUpsertCollection.Name)]
public sealed class SupplierUpsertServiceTests(SupplierUpsertFixture fx)
{
    private static SupplierProductDto Dto(
        string externalId, decimal price, IReadOnlyList<VariantDto>? variants = null, bool inStock = true) => new(
        PlatformCode.Rakumart, externalId, $"https://www.rakumart.com.br/product/{externalId}",
        "Fone TWS Bluetooth 5.3 — Atacado", Currency.CNY, price,
        [new PriceTierDto(2, price), new PriceTierDto(50, price - 1)],
        Moq: 2, WeightKg: 0.25m, ImageUrl: "https://cdn/x.jpg", Images: ["https://cdn/x.jpg", "https://cdn/y.jpg"],
        Variants: variants ?? [],
        Seller: new SellerDto("shop888", "TWS Factory Store", 4.8m, 87, null),
        SoldCount: 1234, ShippingEstimateBrl: 45m, InStock: inStock,
        Attributes: new JsonObject { ["source"] = "dom" }, CapturedAt: DateTimeOffset.UtcNow);

    private static IFxRateProvider FxReturning(decimal rate)
    {
        var fxProvider = Substitute.For<IFxRateProvider>();
        fxProvider.GetAsync(Currency.CNY, Arg.Any<CancellationToken>())
            .Returns(new FxRateSnapshot(FxPair.CNYBRL, rate, DateTimeOffset.UtcNow, "test"));
        return fxProvider;
    }

    private SupplierUpsertService CreateService(IFxRateProvider fxProvider, ILogger<SupplierUpsertService>? log = null) =>
        new(fx.DbFactory, fxProvider, TimeProvider.System, log ?? new ListLogger<SupplierUpsertService>());

    [Fact]
    public async Task Upsert_2x_atualiza_preco_gera_2_price_history_e_zera_variante_removida()
    {
        // Critério de aceite 7
        var externalId = $"UP-{Guid.NewGuid():N}";
        var service = CreateService(FxReturning(0.75m));

        VariantDto VarA(int stock) => new(
            "SKU-A", new Dictionary<string, string> { ["Cor"] = "Preto" }, 10m, stock, "Cor=Preto", null);
        var varB = new VariantDto(
            "SKU-B", new Dictionary<string, string> { ["Cor"] = "Branco" }, 10m, 7, "Cor=Branco", null);

        var id1 = await service.UpsertAsync(Dto(externalId, 10m, [VarA(5), varB]), categoryId: null, CancellationToken.None);
        var id2 = await service.UpsertAsync(Dto(externalId, 11m, [VarA(6)]), categoryId: null, CancellationToken.None);

        id2.Should().Be(id1, "upsert por (platform_id, external_id) não cria produto novo");

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var products = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.ExternalId == externalId).ToListAsync();
        products.Should().ContainSingle().Which.CurrentPriceOrig.Should().Be(11m);
        products[0].TitleNormalized.Should().Be("fone tws bluetooth 5.3 — atacado");
        products[0].Attributes.RootElement.GetProperty("priceTiers").GetArrayLength().Should().Be(2);

        var history = await db.PriceHistory.AsNoTracking()
            .Where(h => h.EntityType == PriceEntityType.SupplierProduct && h.EntityId == id1)
            .OrderBy(h => h.CapturedAt).ToListAsync();
        history.Should().HaveCount(2, "cada captura insere 1 linha em price_history");
        history[0].Price.Should().Be(10m);
        history[1].Price.Should().Be(11m);

        var variants = await db.ProductVariants.AsNoTracking()
            .Where(v => v.SupplierProductId == id1).OrderBy(v => v.Sku).ToListAsync();
        variants.Should().HaveCount(2, "variantes não duplicam nem são deletadas");
        variants.Single(v => v.Sku == "SKU-A").Stock.Should().Be(6);
        variants.Single(v => v.Sku == "SKU-B").Stock.Should().Be(0, "variante ausente na 2ª captura zera o estoque");

        var seller = await db.Sellers.AsNoTracking().SingleAsync(s => s.ExternalId == "shop888");
        seller.Name.Should().Be("TWS Factory Store");
        products[0].SellerId.Should().Be(seller.Id);
    }

    [Fact]
    public async Task PriceBrl_usa_fx_quando_disponivel()
    {
        var externalId = $"FX-{Guid.NewGuid():N}";
        var service = CreateService(FxReturning(0.80m));

        var id = await service.UpsertAsync(Dto(externalId, 10m), categoryId: null, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var row = await db.PriceHistory.AsNoTracking().SingleAsync(h => h.EntityId == id);
        row.PriceBrl.Should().Be(8.00m);
        row.FxRate.Should().Be(0.80m);
        row.Currency.Should().Be(Currency.CNY);
    }

    [Fact]
    public async Task Sem_fx_grava_price_brl_igual_price_e_loga_warning()
    {
        var externalId = $"NF-{Guid.NewGuid():N}";
        var fxProvider = Substitute.For<IFxRateProvider>();
        fxProvider.GetAsync(Arg.Any<Currency>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new FxRateUnavailableException("sem cotação fresca"));
        var log = new ListLogger<SupplierUpsertService>();
        var service = CreateService(fxProvider, log);

        var id = await service.UpsertAsync(Dto(externalId, 10m), categoryId: null, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var row = await db.PriceHistory.AsNoTracking().SingleAsync(h => h.EntityId == id);
        row.PriceBrl.Should().Be(10m, "fallback: sem câmbio, price_brl = price");
        row.FxRate.Should().BeNull();
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("câmbio"));
    }

    [Fact]
    public async Task Produto_esgotado_grava_status_OutOfStock()
    {
        // Critério de aceite 4 (metade da persistência)
        var externalId = $"OS-{Guid.NewGuid():N}";
        var service = CreateService(FxReturning(0.75m));

        await service.UpsertAsync(Dto(externalId, 5m, inStock: false), categoryId: null, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var product = await db.SupplierProducts.AsNoTracking().SingleAsync(p => p.ExternalId == externalId);
        product.Status.Should().Be(ProductStatus.OutOfStock);
    }
}

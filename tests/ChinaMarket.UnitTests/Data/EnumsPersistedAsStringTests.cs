using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Data;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class EnumsPersistedAsStringTests(PostgresFixture pg)
{
    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(pg.ConnectionString, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    [Fact]
    public async Task Status_e_method_de_ProductMatch_sao_persistidos_como_texto_PascalCase()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var match = new ProductMatch
        {
            SupplierProduct = TestData.NewSupplierProduct(),
            MarketplaceListing = TestData.NewMarketplaceListing(),
            SimilarityScore = 0.9123m,
            Status = MatchStatus.Review,
            Method = MatchMethod.EmbeddingLlm,
        };
        db.ProductMatches.Add(match);
        await db.SaveChangesAsync();

        var status = await db.Database.SqlQueryRaw<string>(
            "SELECT status AS \"Value\" FROM product_match WHERE id = {0}", match.Id).SingleAsync();
        status.Should().Be("Review");

        var method = await db.Database.SqlQueryRaw<string>(
            "SELECT method AS \"Value\" FROM product_match WHERE id = {0}", match.Id).SingleAsync();
        method.Should().Be("EmbeddingLlm");
    }

    [Fact]
    public async Task Currency_e_status_de_SupplierProduct_sao_persistidos_como_texto()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var sp = TestData.NewSupplierProduct();
        db.SupplierProducts.Add(sp);
        await db.SaveChangesAsync();

        var currency = await db.Database.SqlQueryRaw<string>(
            "SELECT currency AS \"Value\" FROM supplier_product WHERE id = {0}", sp.Id).SingleAsync();
        currency.Should().Be("USD");

        var status = await db.Database.SqlQueryRaw<string>(
            "SELECT status AS \"Value\" FROM supplier_product WHERE id = {0}", sp.Id).SingleAsync();
        status.Should().Be("Active");
    }
}

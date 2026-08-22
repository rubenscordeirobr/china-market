using ChinaMarket.Core.Data;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Data;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class VectorRoundTripTests(PostgresFixture pg)
{
    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(pg.ConnectionString, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    [Fact]
    public async Task Embedding_de_1536_dimensoes_grava_le_e_ordena_por_distancia_de_cosseno()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var values = new float[1536];
        values[0] = 1f;
        values[1535] = 0.5f;

        var sp = TestData.NewSupplierProduct();
        sp.TitleEmbedding = new Vector(values);
        db.SupplierProducts.Add(sp);
        await db.SaveChangesAsync();

        var stored = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.Id == sp.Id)
            .Select(p => p.TitleEmbedding)
            .SingleAsync();
        stored.Should().NotBeNull();
        stored!.ToArray().Should().HaveCount(1536).And.Equal(values);

        var query = new Vector(values);
        var nearestId = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.TitleEmbedding != null)
            .OrderBy(p => p.TitleEmbedding!.CosineDistance(query))
            .Select(p => p.Id)
            .FirstAsync();
        nearestId.Should().Be(sp.Id);
    }
}

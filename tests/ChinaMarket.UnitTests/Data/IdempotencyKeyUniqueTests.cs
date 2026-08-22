using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Data;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class IdempotencyKeyUniqueTests(PostgresFixture pg)
{
    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(pg.ConnectionString, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    [Fact]
    public async Task Dois_pedidos_com_a_mesma_idempotency_key_lancam_DbUpdateException()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var user = TestData.NewUser();
        var match = new ProductMatch
        {
            SupplierProduct = TestData.NewSupplierProduct(),
            MarketplaceListing = TestData.NewMarketplaceListing(),
            SimilarityScore = 0.95m,
        };
        var opportunity = TestData.NewOpportunity(match);
        db.Add(user);
        db.Add(opportunity);
        await db.SaveChangesAsync();

        var key = $"idem-{Guid.NewGuid():N}";
        PurchaseOrder NewOrder() => new()
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            OpportunityId = opportunity.Id,
            PlatformId = 2,
            RequestedQty = 1,
            EstTotalBrl = 199.90m,
            FxRateLocked = 5.43m,
            IdempotencyKey = key,
        };

        db.PurchaseOrders.Add(NewOrder());
        await db.SaveChangesAsync();

        db.PurchaseOrders.Add(NewOrder());
        var act = () => db.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateException>();
    }
}

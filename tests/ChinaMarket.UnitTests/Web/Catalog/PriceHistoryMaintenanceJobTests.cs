using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.UnitTests.Web;
using ChinaMarket.Web.Jobs;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Web.Catalog;

/// <summary>
/// Cenário 8 do spec 01-06: chunks &gt; 30 dias são comprimidos pelo job e a 2ª execução é
/// idempotente (policies com <c>if_not_exists</c>). Os dados antigos são inseridos ANTES de
/// qualquer compressão — chunks comprimidos são append-only.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class PriceHistoryMaintenanceJobTests(PostgresFixture pg) : IAsyncLifetime
{
    private string _cs = null!;

    public async Task InitializeAsync()
    {
        _cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "price_maintenance_tests");
        await using var db = NewDb();
        await db.Database.MigrateAsync();
        if (!await db.PriceHistory.AnyAsync())
        {
            // captured_at 45 dias atrás → chunk elegível para compressão (> 30 d)
            var old = DateTimeOffset.UtcNow.AddDays(-45);
            for (var i = 0; i < 48; i++)
            {
                db.PriceHistory.Add(new PriceHistory
                {
                    EntityType = PriceEntityType.SupplierProduct,
                    EntityId = 424_242,
                    Price = 10m + i,
                    Currency = Currency.CNY,
                    PriceBrl = 7.5m,
                    CapturedAt = old.AddHours(i),
                });
            }
            await db.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Job_comprime_chunks_antigos_e_e_idempotente()
    {
        var job = new PriceHistoryMaintenanceJob(
            Factory(), Options.Create(new RetentionOptions()), NullLogger<PriceHistoryMaintenanceJob>.Instance);

        await job.ExecuteAsync(CancellationToken.None);

        await using (var db = NewDb())
        {
            var compressed = await db.Database.SqlQueryRaw<long>(
                "SELECT number_compressed_chunks::bigint AS \"Value\" FROM hypertable_compression_stats('price_history')")
                .SingleAsync();
            compressed.Should().BeGreaterThan(0);

            var retention = await db.Database.SqlQueryRaw<long>(
                "SELECT count(*)::bigint AS \"Value\" FROM timescaledb_information.jobs " +
                "WHERE proc_name = 'policy_retention' AND hypertable_name = 'price_history'")
                .SingleAsync();
            retention.Should().Be(1);
        }

        // 2ª execução não pode falhar por policy duplicada (if_not_exists) nem por chunk já comprimido
        var act = () => job.ExecuteAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Dados antigos continuam legíveis após a compressão
        await using var db2 = NewDb();
        var rows = await db2.PriceHistory.AsNoTracking()
            .CountAsync(h => h.EntityId == 424_242 && h.EntityType == PriceEntityType.SupplierProduct);
        rows.Should().Be(48);
    }

    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(_cs, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    private TestDbContextFactory Factory() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(_cs, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);
}

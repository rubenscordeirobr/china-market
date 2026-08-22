using ChinaMarket.Core.Data;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Data;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class ModelSnapshotUpToDateTests(PostgresFixture pg)
{
    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(pg.ConnectionString, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    [Fact]
    public void Snapshot_da_ultima_migration_esta_sincronizado_com_o_modelo()
    {
        using var db = NewDb();

        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot?.Model;
        snapshot.Should().NotBeNull("a migration InitialSchema deve existir com seu ModelSnapshot");

        if (snapshot is IMutableModel mutable)
        {
            snapshot = mutable.FinalizeModel();
        }
        snapshot = db.GetService<IModelRuntimeInitializer>().Initialize((IModel)snapshot!);

        var hasDifferences = db.GetService<IMigrationsModelDiffer>().HasDifferences(
            ((IModel)snapshot).GetRelationalModel(),
            db.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        hasDifferences.Should().BeFalse("toda mudança de modelo exige uma nova migration");
    }
}

using System.Diagnostics.CodeAnalysis;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChinaMarket.UnitTests.Fixtures;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder()
        .WithImage("timescale/timescaledb-ha:pg17")
        .WithDatabase("chinamarket_test")
        .WithUsername("test")
        .WithPassword("test")
        .WithCommand("-c", "shared_preload_libraries=timescaledb")
        .Build();

    public string ConnectionString => Container.GetConnectionString();
    public Task InitializeAsync() => Container.StartAsync();
    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

[CollectionDefinition(nameof(PostgresCollection))]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit: collection definitions terminam em 'Collection'.")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

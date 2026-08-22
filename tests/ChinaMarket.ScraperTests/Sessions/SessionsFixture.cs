using System.Diagnostics.CodeAnalysis;
using ChinaMarket.Core.Data;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

/// <summary>
/// Infra efêmera para os testes de sessão: Postgres (timescaledb-ha:pg17, migrado) + Redis.
/// Expõe uma <see cref="IDbContextFactory{AppDbContext}"/> e o multiplexer do Redis.
/// </summary>
public sealed class SessionsFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder()
        .WithImage("timescale/timescaledb-ha:pg17")
        .WithDatabase("chinamarket_sessions")
        .WithUsername("test")
        .WithPassword("test")
        .WithCommand("-c", "shared_preload_libraries=timescaledb")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7-alpine").Build();

    /// <summary>Factory de contexto sobre o container Postgres.</summary>
    public IDbContextFactory<AppDbContext> DbFactory { get; private set; } = null!;

    /// <summary>Multiplexer do Redis efêmero.</summary>
    public IConnectionMultiplexer Redis { get; private set; } = null!;

    /// <summary>Connection string do Postgres.</summary>
    public string PostgresConnectionString => _pg.GetConnectionString();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_pg.StartAsync(), _redis.StartAsync());
        Redis = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
        DbFactory = new TestDbContextFactory(_pg.GetConnectionString());
        await using var db = await DbFactory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        Redis?.Dispose();
        await _redis.DisposeAsync();
        await _pg.DisposeAsync();
    }

    /// <summary>Factory mínima de <see cref="AppDbContext"/> para os testes (sem DI completo).</summary>
    private sealed class TestDbContextFactory(string cs) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector())
            .UseSnakeCaseNamingConvention()
            .Options);
    }
}

/// <summary>Collection que compartilha o <see cref="SessionsFixture"/> entre as classes de teste.</summary>
[CollectionDefinition(Name)]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit para collection definitions.")]
public sealed class SessionsCollection : ICollectionFixture<SessionsFixture>
{
    public const string Name = "sessions";
}

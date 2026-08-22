using ChinaMarket.Core.Data;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Postgres 17 + Timescale/pgvector (mesma imagem do compose 00-02) com as migrations REAIS
/// aplicadas — traz os seeds de <c>platform</c>/<c>category</c>/<c>scrape_job</c> que os testes de
/// integração usam. <see cref="ResetAsync"/> trunca as tabelas de dados preservando os seeds.
/// </summary>
public sealed class PostgresTimescaleFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pg = new PostgreSqlBuilder()
        .WithImage("timescale/timescaledb-ha:pg17")
        .WithDatabase("chinamarket_test")
        .WithUsername("chinamarket")
        .WithPassword("chinamarket")
        .WithCommand("-c", "shared_preload_libraries=timescaledb")
        .Build();

    /// <summary>Connection string do container (disponível após <see cref="InitializeAsync"/>).</summary>
    public string ConnectionString => _pg.GetConnectionString();

    /// <summary>Factory de contexto sobre o container.</summary>
    public IDbContextFactory<AppDbContext> Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        Factory = new TestDbContextFactory(ConnectionString);
        await using var db = await Factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
    }

    /// <summary>Trunca as tabelas de dados (mantém seeds de <c>platform</c>/<c>category</c>/<c>scrape_job</c>).</summary>
    public async Task ResetAsync()
    {
        await using var db = await Factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE supplier_product, product_variant, seller, price_history, scrape_run, bot_session, proxy RESTART IDENTITY CASCADE");
    }

    public Task DisposeAsync() => _pg.DisposeAsync().AsTask();

    /// <summary>Factory mínima (sem DI completo), com a MESMA configuração de produção do Npgsql.</summary>
    private sealed class TestDbContextFactory(string cs) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector())
            .UseSnakeCaseNamingConvention()
            .Options);
    }
}

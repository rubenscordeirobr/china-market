using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

/// <summary>Redis efêmero (Testcontainers) compartilhado pelos testes de throttle e resiliência.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder().WithImage("redis:7-alpine").Build();

    /// <summary>Multiplexer conectado ao container (disponível após <see cref="InitializeAsync"/>).</summary>
    public ConnectionMultiplexer Connection { get; private set; } = null!;

    /// <summary>Connection string do container (WorkerHostFactory dos testes de integração, 01-07).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Connection = await ConnectionMultiplexer.ConnectAsync(_container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        Connection?.Dispose();
        await _container.DisposeAsync();
    }
}

/// <summary>Collection que compartilha o <see cref="RedisFixture"/> entre as classes de teste.</summary>
[CollectionDefinition(Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Convenção do xUnit para collection definitions (mesmo padrão do PostgresCollection)")]
public sealed class RedisCollection : ICollectionFixture<RedisFixture>
{
    public const string Name = "scraper-redis";
}

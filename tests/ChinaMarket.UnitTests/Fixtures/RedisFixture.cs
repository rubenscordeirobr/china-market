using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace ChinaMarket.UnitTests.Fixtures;

/// <summary>
/// Redis efêmero (Testcontainers) compartilhado pelos testes de câmbio, seguindo o padrão do
/// <see cref="PostgresFixture"/>. Usado como class fixture (<c>IClassFixture&lt;RedisFixture&gt;</c>)
/// para poder conviver com a <see cref="PostgresCollection"/> na mesma classe de teste.
/// </summary>
public sealed class RedisFixture : IAsyncLifetime
{
    public RedisContainer Container { get; } = new RedisBuilder().WithImage("redis:7-alpine").Build();

    /// <summary>Multiplexer conectado ao container (disponível após <see cref="InitializeAsync"/>).</summary>
    public ConnectionMultiplexer Connection { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Container.StartAsync();
        Connection = await ConnectionMultiplexer.ConnectAsync(Container.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        Connection?.Dispose();
        await Container.DisposeAsync();
    }
}

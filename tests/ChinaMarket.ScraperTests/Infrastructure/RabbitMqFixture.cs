using Testcontainers.RabbitMq;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>RabbitMQ efêmero (Testcontainers) para os testes de integração do worker (spec 01-07).</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder()
        .WithImage("rabbitmq:3.13-management-alpine")   // mesma imagem do docker-compose/CI (00-02)
        .Build();

    /// <summary>Connection string AMQP (<c>amqp://user:pass@host:port/</c>).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

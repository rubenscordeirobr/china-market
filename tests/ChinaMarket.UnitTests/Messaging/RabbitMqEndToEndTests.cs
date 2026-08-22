using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChinaMarket.UnitTests.Messaging;

/// <summary>
/// Ponta a ponta contra o RabbitMQ do docker-compose local (spec 00-06, critérios 1–2).
/// Só executa com <c>CHINAMARKET_E2E=1</c> e credenciais em <c>RabbitMq__Username</c>/<c>RabbitMq__Password</c>
/// (valores do .env); sem isso é no-op — a categoria Integration é opcional no CI.
/// O consumo em si é comprovado nos logs dos workers rodando fora do processo de teste.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RabbitMqEndToEndTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("CHINAMARKET_E2E") == "1";

    private static IConfiguration BuildConfiguration() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = "localhost",
            ["RabbitMq:Port"] = "5672",
            ["RabbitMq:VirtualHost"] = "/",
        })
        .AddEnvironmentVariables()   // RabbitMq__Username / RabbitMq__Password
        .Build();

    [Fact]
    public async Task Publica_ScrapeRequested_smoke_e_PurchaseRequested_com_prioridade_10()
    {
        if (!Enabled)
            return;

        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddChinaMarketMassTransit(BuildConfiguration(), registerConsumers: null)
            .BuildServiceProvider(true);

        var bus = provider.GetRequiredService<IBusControl>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await bus.StartAsync(cts.Token);
        try
        {
            var correlationId = Guid.NewGuid();
            await bus.Publish(new ScrapeRequested(0, PlatformCode.Rakumart, ScrapeJobType.SmokeTest,
                null, ["e2e"], correlationId, DateTimeOffset.UtcNow), cts.Token);
            await bus.Publish(new PurchaseRequested(Guid.NewGuid(), PlatformCode.Rakumart, DateTimeOffset.UtcNow),
                p => p.SetPriority(10), cts.Token);
        }
        finally
        {
            await bus.StopAsync(cts.Token);
        }
    }

    [Fact]
    public async Task Fila_purchase_e_classica_com_x_max_priority_10_e_filas_de_scrape_sao_quorum()
    {
        if (!Enabled)
            return;

        using var http = ManagementClient();

        using var purchase = JsonDocument.Parse(await http.GetStringAsync("/api/queues/%2F/purchase"));
        purchase.RootElement.GetProperty("arguments").GetProperty("x-max-priority").GetInt32().Should().Be(10);
        purchase.RootElement.GetProperty("type").GetString().Should().Be("classic");

        using var supplier = JsonDocument.Parse(await http.GetStringAsync("/api/queues/%2F/scrape.supplier"));
        supplier.RootElement.GetProperty("arguments").GetProperty("x-queue-type").GetString().Should().Be("quorum");

        using var marketplace = JsonDocument.Parse(await http.GetStringAsync("/api/queues/%2F/scrape.marketplace"));
        marketplace.RootElement.GetProperty("arguments").GetProperty("x-queue-type").GetString().Should().Be("quorum");
    }

    private static HttpClient ManagementClient()
    {
        var user = Environment.GetEnvironmentVariable("RabbitMq__Username") ?? "guest";
        var pass = Environment.GetEnvironmentVariable("RabbitMq__Password") ?? "guest";
        var http = new HttpClient { BaseAddress = new Uri("http://localhost:15672") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}")));
        return http;
    }
}

using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Worker.Purchase.Consumers;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using MarketplaceScrapeRequestedConsumer = ChinaMarket.Worker.Marketplace.Consumers.ScrapeRequestedConsumer;

namespace ChinaMarket.UnitTests.Messaging;

/// <summary>Topologia in-memory (MassTransit TestHarness): consumers placeholder consomem seus tipos.</summary>
[Trait("Category", "Messaging")]
public sealed class MassTransitTopologyTests
{
    // O consumer real do Worker.Supplier (SupplierScrapeConsumer, spec 01-05) é coberto pelos
    // testes Category=Pipeline em tests/ChinaMarket.ScraperTests/Pipeline (TestHarness + Testcontainers).

    [Fact]
    public async Task ScrapeRequested_e_consumido_pelo_placeholder_do_marketplace()
    {
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<MarketplaceScrapeRequestedConsumer>())
            .BuildServiceProvider(true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        await harness.Bus.Publish(new ScrapeRequested(2, PlatformCode.MercadoLivre, ScrapeJobType.MarketplaceSearch, null, ["fone bluetooth"], Guid.NewGuid(), DateTimeOffset.UtcNow));

        (await harness.GetConsumerHarness<MarketplaceScrapeRequestedConsumer>().Consumed.Any<ScrapeRequested>()).Should().BeTrue();
    }

    [Fact]
    public async Task Os_3_consumers_da_fila_purchase_compartilham_o_endpoint_e_consomem_seus_tipos()
    {
        // Registra com as ConsumerDefinitions reais: os três apontam para o endpoint `purchase`
        // e ConfigurePurchaseQueue é aplicado uma única vez (guard do MassTransitExtensions).
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddMassTransitTestHarness(x =>
            {
                x.AddConsumer<PurchaseRequestedConsumer, PurchaseRequestedConsumerDefinition>();
                x.AddConsumer<CheckoutApprovedConsumer, CheckoutApprovedConsumerDefinition>();
                x.AddConsumer<PurchaseResumedConsumer, PurchaseResumedConsumerDefinition>();
            })
            .BuildServiceProvider(true);
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();

        var orderId = Guid.NewGuid();
        await harness.Bus.Publish(new PurchaseRequested(orderId, PlatformCode.Rakumart, DateTimeOffset.UtcNow));
        await harness.Bus.Publish(new CheckoutApproved(orderId, Guid.NewGuid(), DateTimeOffset.UtcNow));
        await harness.Bus.Publish(new PurchaseResumed(orderId, "captcha-token", DateTimeOffset.UtcNow));

        (await harness.GetConsumerHarness<PurchaseRequestedConsumer>().Consumed.Any<PurchaseRequested>()).Should().BeTrue();
        (await harness.GetConsumerHarness<CheckoutApprovedConsumer>().Consumed.Any<CheckoutApproved>()).Should().BeTrue();
        (await harness.GetConsumerHarness<PurchaseResumedConsumer>().Consumed.Any<PurchaseResumed>()).Should().BeTrue();
    }
}

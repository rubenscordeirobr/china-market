using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using MarketplaceScrapeRequestedConsumer = ChinaMarket.Worker.Marketplace.Consumers.ScrapeRequestedConsumer;

namespace ChinaMarket.UnitTests.Messaging;

/// <summary>
/// Fan-out de <c>ScrapeRequested</c> para as duas filas de scrape (spec 00-06): o placeholder do
/// Marketplace (até 02-04) descarta mensagens cuja plataforma não é sua. O lado Supplier virou o
/// consumer real (spec 01-05) e roteia por <c>Kind</c> — coberto em ChinaMarket.ScraperTests/Pipeline.
/// </summary>
[Trait("Category", "Messaging")]
public sealed class PlatformRoutingTests
{
    private static ConsumeContext<ScrapeRequested> ContextFor(PlatformCode platform)
    {
        var ctx = Substitute.For<ConsumeContext<ScrapeRequested>>();
        ctx.Message.Returns(new ScrapeRequested(1, platform, ScrapeJobType.SmokeTest, null, [], Guid.NewGuid(), DateTimeOffset.UtcNow));
        return ctx;
    }

    [Theory]
    [InlineData(PlatformCode.Rakumart)]
    [InlineData(PlatformCode.AliExpress)]
    public async Task Marketplace_descarta_plataformas_de_fornecedor(PlatformCode platform)
    {
        var logger = new CollectingLogger<MarketplaceScrapeRequestedConsumer>();
        var consumer = new MarketplaceScrapeRequestedConsumer(logger);

        await consumer.Consume(ContextFor(platform));

        logger.Entries.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, string Message)>(e =>
                e.Level == LogLevel.Debug && e.Message.Contains("descartado", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(PlatformCode.MercadoLivre)]
    [InlineData(PlatformCode.Shopee)]
    public async Task Marketplace_processa_plataformas_de_marketplace(PlatformCode platform)
    {
        var logger = new CollectingLogger<MarketplaceScrapeRequestedConsumer>();
        var consumer = new MarketplaceScrapeRequestedConsumer(logger);

        await consumer.Consume(ContextFor(platform));

        logger.Entries.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, string Message)>(e =>
                e.Level == LogLevel.Information && e.Message.Contains("[placeholder]", StringComparison.Ordinal));
    }

    /// <summary>Logger que apenas coleta (nível, mensagem formatada) para asserções.</summary>
    private sealed class CollectingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}

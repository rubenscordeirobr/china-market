using System.Text.Json;
using System.Text.Json.Serialization;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Worker.Supplier.Consumers;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Messaging;

/// <summary>
/// Compatibilidade do contrato estendido (spec 01-05): JSON no formato ANTIGO (00-06, sem
/// <c>ScrapeRunId</c>/<c>Kind</c>) desserializa com defaults e o consumer o ignora com warning —
/// mensagens em trânsito durante o deploy não explodem.
/// </summary>
[Trait("Category", "Messaging")]
public sealed class ScrapeRequestedCompatibilityTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    private const string LegacyPayload = """
        {
          "scrapeJobId": 7,
          "platform": "Rakumart",
          "jobType": "SupplierCatalog",
          "categoryId": 3,
          "keywords": ["fone bluetooth"],
          "correlationId": "0f7a0d43-1111-4222-8333-444455556666",
          "requestedAt": "2026-08-20T12:00:00+00:00"
        }
        """;

    [Fact]
    public void Json_antigo_desserializa_com_ScrapeRunId_0_e_Kind_Supplier()
    {
        var m = JsonSerializer.Deserialize<ScrapeRequested>(LegacyPayload, Json)!;

        m.ScrapeJobId.Should().Be(7);
        m.Platform.Should().Be(PlatformCode.Rakumart);
        m.ScrapeRunId.Should().Be(0);
        m.Kind.Should().Be(ScrapeKind.Supplier);
        m.MaxPages.Should().BeNull();
        m.MaxItems.Should().BeNull();
    }

    [Fact]
    public async Task Consumer_ignora_mensagem_legada_com_warning_sem_tocar_o_pipeline()
    {
        var m = JsonSerializer.Deserialize<ScrapeRequested>(LegacyPayload, Json)!;
        var logger = new CollectingLogger<SupplierScrapeConsumer>();
        // pipeline/tracker nunca são tocados no caminho legado — null! prova isso (NRE = regressão)
        var consumer = new SupplierScrapeConsumer(null!, null!, new Pipeline.FakeHostLifetime(), logger);
        var ctx = Substitute.For<ConsumeContext<ScrapeRequested>>();
        ctx.Message.Returns(m);

        await consumer.Consume(ctx);

        logger.Entries.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, string Message)>(e =>
                e.Level == LogLevel.Warning && e.Message.Contains("legado", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Consumer_ignora_Kind_Marketplace_sem_tocar_o_pipeline()
    {
        var m = new ScrapeRequested(3, PlatformCode.MercadoLivre, ScrapeJobType.MarketplaceSearch, 3, [],
            Guid.NewGuid(), DateTimeOffset.UtcNow, 42, ScrapeKind.Marketplace);
        var logger = new CollectingLogger<SupplierScrapeConsumer>();
        var consumer = new SupplierScrapeConsumer(null!, null!, new Pipeline.FakeHostLifetime(), logger);
        var ctx = Substitute.For<ConsumeContext<ScrapeRequested>>();
        ctx.Message.Returns(m);

        await consumer.Consume(ctx);

        logger.Entries.Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, string Message)>(e =>
                e.Level == LogLevel.Debug && e.Message.Contains("descartado", StringComparison.Ordinal));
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

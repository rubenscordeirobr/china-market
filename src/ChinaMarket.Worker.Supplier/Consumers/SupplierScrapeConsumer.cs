using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Pipeline;
using MassTransit;

namespace ChinaMarket.Worker.Supplier.Consumers;

/// <summary>
/// Consumer real da fila <c>scrape.supplier</c> (spec 01-05, substitui o placeholder de 00-06):
/// roteia por <see cref="ScrapeKind"/> (fan-out — mensagens de marketplace são ack'adas sem efeito),
/// descarta mensagens legadas sem <c>ScrapeRunId</c>, garante idempotência via
/// <see cref="ScrapeRunTracker.TryStartAsync"/> (+ retomada de stale em redelivery) e delega ao
/// <see cref="SupplierPipeline"/> com token linkado ao shutdown do host (cancelamento gracioso).
/// </summary>
public sealed class SupplierScrapeConsumer(
    SupplierPipeline pipeline,
    ScrapeRunTracker tracker,
    IHostApplicationLifetime lifetime,
    ILogger<SupplierScrapeConsumer> log) : IConsumer<ScrapeRequested>
{
    /// <summary>Runs <c>Running</c> há mais que isso são considerados órfãos e retomados no redelivery.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(60);

    /// <inheritdoc />
    public async Task Consume(ConsumeContext<ScrapeRequested> context)
    {
        var m = context.Message;
        if (m.Kind != ScrapeKind.Supplier)
        {
            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("ScrapeRequested {Kind} descartado (fila supplier)", m.Kind);
            return;   // roteamento do fan-out de 00-06: ack sem efeito
        }

        if (m.ScrapeRunId == 0)
        {
            log.LogWarning("ScrapeRequested legado sem ScrapeRunId (job {Job}); ignorado", m.ScrapeJobId);
            return;
        }

        // Cancelamento gracioso: token da mensagem + shutdown do host (SIGTERM → ShutdownTimeout 90 s)
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping);

        var started = await tracker.TryStartAsync(m.ScrapeRunId, cts.Token)
            || (context.GetRedeliveryCount() > 0 && await tracker.TryResumeStaleAsync(m.ScrapeRunId, StaleAfter, cts.Token));
        if (!started)
        {
            if (log.IsEnabled(LogLevel.Information))
                log.LogInformation("run {Run} já processado/em andamento — duplicata ignorada", m.ScrapeRunId);
            return;
        }

        using var scope = log.BeginScope(new Dictionary<string, object>
        {
            ["ScrapeRunId"] = m.ScrapeRunId,
            ["CorrelationId"] = m.CorrelationId,
            ["Platform"] = m.Platform,
        });
        using var activity = ChinaMarketActivitySource.Instance.StartActivity("scrape.supplier.run");
        await pipeline.RunAsync(m, cts.Token);
    }
}

/// <summary>
/// Liga o consumer à fila <c>scrape.supplier</c> (prefetch 1, quorum, TTL 12 h — 00-06) com retry em
/// intervalos e <c>Ignore&lt;&gt;</c> das exceções que não adianta repetir: quota esgotada e falta de
/// proxy/conta vão direto para a <c>scrape.supplier_error</c> (DLQ) quando rethrow, ou são ack'adas
/// quando o pipeline as absorve.
/// </summary>
public sealed class SupplierScrapeConsumerDefinition : ConsumerDefinition<SupplierScrapeConsumer>
{
    /// <summary>Fixa o endpoint em <see cref="Queues.ScrapeSupplier"/>.</summary>
    public SupplierScrapeConsumerDefinition() => EndpointName = Queues.ScrapeSupplier;

    /// <inheritdoc />
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<SupplierScrapeConsumer> consumerConfigurator, IRegistrationContext context)
        => MassTransitExtensions.ConfigureScrapeSupplierQueue(endpointConfigurator, r =>
        {
            r.Intervals(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));
            r.Ignore<QuotaExceededException>();
            r.Ignore<NoProxyAvailableException>();
            r.Ignore<NoAccountAvailableException>();
        });
}

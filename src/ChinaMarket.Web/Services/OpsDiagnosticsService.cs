using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using MassTransit;

namespace ChinaMarket.Web.Services;

/// <summary>
/// Diagnóstico da tela de Operações (spec 00-06 §8): publica um <c>ScrapeRequested</c> de smoke test
/// na fila e um <c>OrderStepChanged</c> fake no Redis, validando o caminho ponta a ponta sem scraper.
/// Componentes não injetam <c>IPublishEndpoint</c> diretamente — padrão Serviços de Aplicação (§1.1).
/// </summary>
public sealed class OpsDiagnosticsService(
    IPublishEndpoint publishEndpoint,
    IProgressPublisher progressPublisher,
    ILogger<OpsDiagnosticsService> log)
{
    /// <summary>
    /// Publica o par de mensagens de teste e retorna o <c>CorrelationId</c> para rastreio nos logs
    /// dos workers (RabbitMQ) e no broadcaster (Redis).
    /// </summary>
    public async Task<Guid> PublishQueueSmokeTestAsync(CancellationToken ct = default)
    {
        var correlationId = Guid.NewGuid();

        await publishEndpoint.Publish(new ScrapeRequested(
            ScrapeJobId: 0,
            Platform: PlatformCode.Rakumart,
            JobType: ScrapeJobType.SmokeTest,
            CategoryId: null,
            Keywords: ["smoke-test"],
            CorrelationId: correlationId,
            RequestedAt: DateTimeOffset.UtcNow), ct);

        await progressPublisher.PublishAsync(ProgressChannels.Orders, new OrderStepChanged(
            OrderId: correlationId,
            Step: PurchaseStep.Queued,
            Status: EventStatus.Ok,
            OrderStatus: OrderStatus.Queued,
            Message: "Teste de fila disparado pela tela de Operações",
            ScreenshotUrl: null,
            OccurredAt: DateTimeOffset.UtcNow), ct);

        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("Teste de fila publicado: ScrapeRequested (SmokeTest) + OrderStepChanged fake, corr={CorrelationId}", correlationId);
        return correlationId;
    }
}

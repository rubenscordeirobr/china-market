using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using MassTransit;

namespace ChinaMarket.Worker.Marketplace.Consumers;

/// <summary>
/// Placeholder da fase 00: apenas loga o comando (o pipeline real chega na fase 02).
/// <c>ScrapeRequested</c> é fan-out para as duas filas de scrape; este worker descarta plataformas
/// que não são de marketplace (na fase 02 vira filtro de roteamento por header <c>platform-role</c>).
/// </summary>
public sealed class ScrapeRequestedConsumer(ILogger<ScrapeRequestedConsumer> log) : IConsumer<ScrapeRequested>
{
    /// <inheritdoc />
    public Task Consume(ConsumeContext<ScrapeRequested> context)
    {
        var m = context.Message;
        if (m.Platform is not (PlatformCode.MercadoLivre or PlatformCode.Shopee))
        {
            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("ScrapeRequested de {Platform} descartado (fila marketplace atende MercadoLivre/Shopee)", m.Platform);
            return Task.CompletedTask;
        }

        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("[placeholder] ScrapeRequested recebido: job={JobId} platform={Platform} type={Type} corr={Corr}",
                m.ScrapeJobId, m.Platform, m.JobType, m.CorrelationId);
        return Task.CompletedTask;
    }
}

/// <summary>Liga o consumer à fila <c>scrape.marketplace</c> com as opções definidas no Core.</summary>
public sealed class ScrapeRequestedConsumerDefinition : ConsumerDefinition<ScrapeRequestedConsumer>
{
    /// <summary>Fixa o endpoint em <see cref="Queues.ScrapeMarketplace"/>.</summary>
    public ScrapeRequestedConsumerDefinition() => EndpointName = Queues.ScrapeMarketplace;

    /// <inheritdoc />
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<ScrapeRequestedConsumer> consumerConfigurator, IRegistrationContext context)
        => MassTransitExtensions.ConfigureScrapeMarketplaceQueue(endpointConfigurator);
}

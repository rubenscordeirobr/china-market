using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using MassTransit;

namespace ChinaMarket.Worker.Purchase.Consumers;

/// <summary>Placeholder da fase 00: apenas loga o comando (o pipeline de compra chega na fase 05).</summary>
public sealed class PurchaseRequestedConsumer(ILogger<PurchaseRequestedConsumer> log) : IConsumer<PurchaseRequested>
{
    /// <inheritdoc />
    public Task Consume(ConsumeContext<PurchaseRequested> context)
    {
        var m = context.Message;
        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("[placeholder] PurchaseRequested recebido: order={OrderId} platform={Platform} requestedAt={RequestedAt}",
                m.OrderId, m.Platform, m.RequestedAt);
        return Task.CompletedTask;
    }
}

/// <summary>Liga o consumer à fila <c>purchase</c> (clássica, prioridade máxima) definida no Core.</summary>
public sealed class PurchaseRequestedConsumerDefinition : ConsumerDefinition<PurchaseRequestedConsumer>
{
    /// <summary>Fixa o endpoint em <see cref="Queues.Purchase"/> (compartilhado pelos 3 consumers).</summary>
    public PurchaseRequestedConsumerDefinition() => EndpointName = Queues.Purchase;

    /// <inheritdoc />
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<PurchaseRequestedConsumer> consumerConfigurator, IRegistrationContext context)
        => MassTransitExtensions.ConfigurePurchaseQueue(endpointConfigurator);
}

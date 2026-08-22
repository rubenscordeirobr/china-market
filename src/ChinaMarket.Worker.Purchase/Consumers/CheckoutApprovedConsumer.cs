using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using MassTransit;

namespace ChinaMarket.Worker.Purchase.Consumers;

/// <summary>Placeholder da fase 00: apenas loga o comando (retomada real do checkout chega na fase 05).</summary>
public sealed class CheckoutApprovedConsumer(ILogger<CheckoutApprovedConsumer> log) : IConsumer<CheckoutApproved>
{
    /// <inheritdoc />
    public Task Consume(ConsumeContext<CheckoutApproved> context)
    {
        var m = context.Message;
        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("[placeholder] CheckoutApproved recebido: order={OrderId} approvedBy={ApprovedBy} approvedAt={ApprovedAt}",
                m.OrderId, m.ApprovedBy, m.ApprovedAt);
        return Task.CompletedTask;
    }
}

/// <summary>Liga o consumer à fila <c>purchase</c> (endpoint compartilhado) definida no Core.</summary>
public sealed class CheckoutApprovedConsumerDefinition : ConsumerDefinition<CheckoutApprovedConsumer>
{
    /// <summary>Fixa o endpoint em <see cref="Queues.Purchase"/> (compartilhado pelos 3 consumers).</summary>
    public CheckoutApprovedConsumerDefinition() => EndpointName = Queues.Purchase;

    /// <inheritdoc />
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<CheckoutApprovedConsumer> consumerConfigurator, IRegistrationContext context)
        => MassTransitExtensions.ConfigurePurchaseQueue(endpointConfigurator);
}

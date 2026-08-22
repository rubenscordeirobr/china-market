using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using MassTransit;

namespace ChinaMarket.Worker.Purchase.Consumers;

/// <summary>Placeholder da fase 00: apenas loga o comando (retomada pós-CAPTCHA/PriceChanged chega na fase 05).</summary>
public sealed class PurchaseResumedConsumer(ILogger<PurchaseResumedConsumer> log) : IConsumer<PurchaseResumed>
{
    /// <inheritdoc />
    public Task Consume(ConsumeContext<PurchaseResumed> context)
    {
        var m = context.Message;
        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("[placeholder] PurchaseResumed recebido: order={OrderId} humanInput={HasHumanInput} at={At}",
                m.OrderId, m.HumanInput is not null, m.At);
        return Task.CompletedTask;
    }
}

/// <summary>Liga o consumer à fila <c>purchase</c> (endpoint compartilhado) definida no Core.</summary>
public sealed class PurchaseResumedConsumerDefinition : ConsumerDefinition<PurchaseResumedConsumer>
{
    /// <summary>Fixa o endpoint em <see cref="Queues.Purchase"/> (compartilhado pelos 3 consumers).</summary>
    public PurchaseResumedConsumerDefinition() => EndpointName = Queues.Purchase;

    /// <inheritdoc />
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<PurchaseResumedConsumer> consumerConfigurator, IRegistrationContext context)
        => MassTransitExtensions.ConfigurePurchaseQueue(endpointConfigurator);
}

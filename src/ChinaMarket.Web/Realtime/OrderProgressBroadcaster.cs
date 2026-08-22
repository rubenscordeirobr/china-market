using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Web.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace ChinaMarket.Web.Realtime;

/// <summary>
/// Consome Redis Pub/Sub (<c>orders:progress</c>/<c>scrapes:progress</c>) e repassa ao SignalR e a
/// assinantes in-process (componentes Blazor injetam esta classe e assinam os eventos C#, sem
/// <c>HubConnection</c>). Arquitetura §1: "BackgroundService dentro do app Blazor consome e repassa
/// via IHubContext&lt;OrderHub&gt;".
/// </summary>
public sealed class OrderProgressBroadcaster(
    IProgressSubscriber subscriber,
    IHubContext<OrderHub> orderHub,
    IHubContext<ScrapeHub> scrapeHub,
    ILogger<OrderProgressBroadcaster> log) : BackgroundService
{
    /// <summary>Assinantes in-process do evento <c>OrderStepChanged</c> (componentes Blazor).</summary>
    public event Func<OrderStepChanged, Task>? OrderStepChanged;

    /// <summary>Assinantes in-process do evento <c>ScrapeRunUpdated</c> (componentes Blazor).</summary>
    public event Func<ScrapeRunUpdated, Task>? ScrapeRunUpdated;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // O Redis pode não estar acessível na subida (paridade com o comportamento do MassTransit para
        // o RabbitMQ): tenta assinar até conseguir, sem derrubar o host (BackgroundServiceExceptionBehavior).
        var ordersSubscribed = false;
        var scrapesSubscribed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!ordersSubscribed)
                {
                    await subscriber.SubscribeAsync<OrderStepChanged>(ProgressChannels.Orders, HandleOrderStepAsync, stoppingToken);
                    ordersSubscribed = true;
                }
                if (!scrapesSubscribed)
                {
                    await subscriber.SubscribeAsync<ScrapeRunUpdated>(ProgressChannels.Scrapes, HandleScrapeRunAsync, stoppingToken);
                    scrapesSubscribed = true;
                }
                if (log.IsEnabled(LogLevel.Information))
                    log.LogInformation("OrderProgressBroadcaster assinando {OrdersChannel} e {ScrapesChannel}",
                        ProgressChannels.Orders, ProgressChannels.Scrapes);
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Redis indisponível para assinar canais de progresso; nova tentativa em 5s");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // Mantém o serviço vivo até o shutdown (as assinaturas são desfeitas pelo próprio token).
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Shutdown normal do host.
        }
    }

    private async Task HandleOrderStepAsync(OrderStepChanged e, CancellationToken token)
    {
        await orderHub.Clients.Group(OrderHub.Group(e.OrderId)).SendAsync("OrderStepChanged", e, token);
        if (OrderStepChanged is { } handlers)
        {
            foreach (var h in handlers.GetInvocationList().Cast<Func<OrderStepChanged, Task>>())
                await SafeInvokeAsync(() => h(e));
        }
    }

    private async Task HandleScrapeRunAsync(ScrapeRunUpdated e, CancellationToken token)
    {
        await scrapeHub.Clients.All.SendAsync("ScrapeRunUpdated", e, token);
        if (ScrapeRunUpdated is { } handlers)
        {
            foreach (var h in handlers.GetInvocationList().Cast<Func<ScrapeRunUpdated, Task>>())
                await SafeInvokeAsync(() => h(e));
        }
    }

    private async Task SafeInvokeAsync(Func<Task> f)
    {
        try
        {
            await f();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Assinante in-process lançou exceção");
        }
    }
}

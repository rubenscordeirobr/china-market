using System.Runtime.CompilerServices;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ChinaMarket.Core.Messaging;

/// <summary>
/// Ponto <b>único</b> de configuração do MassTransit/RabbitMQ (arquitetura §1.1; agente devops-infra:
/// "retry + DLQ configurados em um único MassTransitExtensions.cs no Core").
/// </summary>
public static class MassTransitExtensions
{
    /// <summary>
    /// Endpoints já configurados. A fila <c>purchase</c> recebe três consumers que compartilham o mesmo
    /// endpoint (<see cref="Queues.Purchase"/>); sem este guard, cada <c>ConsumerDefinition</c> aplicaria
    /// retry/prioridade de novo no mesmo configurator (retries aninhados).
    /// </summary>
    private static readonly ConditionalWeakTable<IReceiveEndpointConfigurator, object> ConfiguredEndpoints = new();

    /// <summary>Registra o bus lendo a seção <c>RabbitMq</c> (Host/Port/VirtualHost/Username/Password).</summary>
    /// <param name="services">Coleção de serviços do host.</param>
    /// <param name="cfg">Configuração raiz (appsettings + user-secrets/env).</param>
    /// <param name="registerConsumers">null no Web (só publica); nos workers registra os consumers da sua fila.</param>
    public static IServiceCollection AddChinaMarketMassTransit(
        this IServiceCollection services, IConfiguration cfg,
        Action<IBusRegistrationConfigurator>? registerConsumers)
    {
        services.Configure<RabbitMqOptions>(cfg.GetSection(RabbitMqOptions.Section));
        var opt = cfg.GetSection(RabbitMqOptions.Section).Get<RabbitMqOptions>() ?? new();

        services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();
            registerConsumers?.Invoke(x);

            x.UsingRabbitMq((ctx, bus) =>
            {
                bus.Host(opt.Host, opt.Port, opt.VirtualHost, h =>
                {
                    h.Username(opt.Username);
                    h.Password(opt.Password);
                    h.Heartbeat(TimeSpan.FromSeconds(30));
                });

                // Mensagens são publicadas (fan-out por tipo); cada fila abaixo assina seus tipos.
                bus.Message<Contracts.PurchaseRequested>(m => m.SetEntityName("chinamarket.purchase-requested"));
                bus.Message<Contracts.CheckoutApproved>(m => m.SetEntityName("chinamarket.checkout-approved"));
                bus.Message<Contracts.PurchaseResumed>(m => m.SetEntityName("chinamarket.purchase-resumed"));
                bus.Message<Contracts.ScrapeRequested>(m => m.SetEntityName("chinamarket.scrape-requested"));
                bus.Message<Contracts.MatchRequested>(m => m.SetEntityName("chinamarket.match-requested"));

                bus.UseChinaMarketBusResilience(ctx);

                // Os endpoints de recepção só são criados no processo que registrou consumers.
                bus.ConfigureEndpoints(ctx);
            });
        });
        return services;
    }

    /// <summary>
    /// Resiliência <b>bus-level</b> compartilhada por todas as filas: retry exponencial em memória,
    /// redelivery agendado e outbox em memória. Exceções marcadas com
    /// <see cref="INonRetryableMessagingException"/> (sem proxy/conta, quota — spec 01-05 C9) são
    /// ignoradas nos dois filtros: sem isso, o retry bus-level re-executava o consumer após o
    /// <c>Ignore&lt;&gt;</c> do endpoint e a re-execução era ack'ada como duplicata pelo guard de
    /// idempotência — a mensagem nunca faultava e a <c>*_error</c> ficava vazia. O filtro é inerte
    /// para as demais exceções (Playwright, timeouts etc.), que seguem re-tentando normalmente.
    /// Público para os testes de pipeline reproduzirem a configuração de produção no TestHarness.
    /// </summary>
    /// <param name="bus">Configurator do bus (RabbitMQ em produção, in-memory nos testes).</param>
    /// <param name="ctx">Contexto de registro (necessário ao outbox em memória).</param>
    public static void UseChinaMarketBusResilience(this IBusFactoryConfigurator bus, IBusRegistrationContext ctx)
    {
        bus.UseMessageRetry(r =>
        {
            r.Exponential(3, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5));
            r.Ignore<Exception>(ex => ex is INonRetryableMessagingException);
        });
        bus.UseDelayedRedelivery(r =>
        {
            r.Intervals(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10));
            r.Ignore<Exception>(ex => ex is INonRetryableMessagingException);
        });
        bus.UseInMemoryOutbox(ctx);
    }

    // ---- Definições por fila (usadas pelos workers via ConsumerDefinition) ----

    /// <summary>
    /// Fila <c>scrape.supplier</c>: quorum, prefetch 1, retry em intervalos.
    /// <paramref name="retry"/> substitui a política default — o worker (01-05) usa
    /// <c>Intervals(2min, 10min)</c> com <c>Ignore&lt;&gt;</c> das exceções de infra/quota, evitando
    /// dois filtros de retry aninhados no mesmo endpoint.
    /// </summary>
    public static void ConfigureScrapeSupplierQueue(IReceiveEndpointConfigurator e, Action<IRetryConfigurator>? retry = null) =>
        ConfigureScrape(e, retry);

    /// <summary>Fila <c>scrape.marketplace</c>: quorum, prefetch 1, retry em intervalos (override como na supplier).</summary>
    public static void ConfigureScrapeMarketplaceQueue(IReceiveEndpointConfigurator e, Action<IRetryConfigurator>? retry = null) =>
        ConfigureScrape(e, retry);

    private static void ConfigureScrape(IReceiveEndpointConfigurator e, Action<IRetryConfigurator>? retry)
    {
        e.PrefetchCount = 1;
        e.ConcurrentMessageLimit = 1;
        e.UseMessageRetry(retry ?? (r => r.Intervals(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5))));
        // Falha após retries → fila *_error (DLQ nativa do MassTransit). Falha de deserialização → *_skipped.
        if (e is IRabbitMqReceiveEndpointConfigurator r)
        {
            r.SetQuorumQueue();
            r.SetQueueArgument("x-message-ttl", (int)TimeSpan.FromHours(12).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Fila <c>purchase</c>: clássica com <c>x-max-priority=10</c> (quorum não suporta prioridade),
    /// prefetch 1 (§7). Compartilhada pelos consumers de <c>PurchaseRequested</c>/<c>CheckoutApproved</c>/
    /// <c>PurchaseResumed</c> — as opções são aplicadas uma única vez por endpoint.
    /// </summary>
    public static void ConfigurePurchaseQueue(IReceiveEndpointConfigurator e)
    {
        if (!MarkConfigured(e))
            return;

        e.PrefetchCount = 1;                  // §7: Purchase Worker com prefetch=1
        e.ConcurrentMessageLimit = 1;
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));
        if (e is IRabbitMqReceiveEndpointConfigurator r)
        {
            r.EnablePriority(10);              // x-max-priority = 10 → mensagens com prioridade 10 passam na frente
            r.SetQueueArgument("x-message-ttl", (int)TimeSpan.FromMinutes(30).TotalMilliseconds);
        }
    }

    /// <summary>Fila <c>match</c> (consumer na fase 03): prefetch 8, até 4 mensagens concorrentes.</summary>
    public static void ConfigureMatchQueue(IReceiveEndpointConfigurator e)
    {
        e.PrefetchCount = 8;
        e.ConcurrentMessageLimit = 4;
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)));
    }

    private static bool MarkConfigured(IReceiveEndpointConfigurator e)
    {
        if (ConfiguredEndpoints.TryGetValue(e, out _))
            return false;
        ConfiguredEndpoints.Add(e, new object());
        return true;
    }
}

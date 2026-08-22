namespace ChinaMarket.Core.Messaging;

/// <summary>
/// Marca exceções que <b>nunca</b> devem ser re-tentadas pelo MassTransit em nenhum nível
/// (endpoint, retry bus-level ou redelivery agendado): a primeira falha já faulta a mensagem,
/// que vai direto para a fila <c>*_error</c> (DLQ) — visível no painel do RabbitMQ (spec 01-05 C9).
/// </summary>
/// <remarks>
/// Sem este marker, o retry bus-level de <see cref="MassTransitExtensions"/> re-executava o consumer
/// após o <c>Ignore&lt;&gt;</c> do endpoint; na re-execução o guard de idempotência tratava a mensagem
/// como duplicata e a ack'ava — a DLQ nunca recebia nada. Implementado por
/// <c>ScrapeInfrastructureException</c> (sem proxy/conta) e <c>QuotaExceededException</c> no
/// Scraping.Core. O filtro global só afeta exceções que implementam o marker; as demais filas
/// (<c>purchase</c>, <c>match</c>, <c>scrape.marketplace</c>) não lançam esses tipos e mantêm o
/// retry/redelivery normal.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "Marker aplicado exclusivamente a exceções; o sufixo comunica exatamente isso.")]
public interface INonRetryableMessagingException;

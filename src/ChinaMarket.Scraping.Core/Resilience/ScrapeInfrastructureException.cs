using ChinaMarket.Core.Messaging;

namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// Falha de infraestrutura do scraping (sem proxy/conta disponível, etc.). Distinta de
/// <see cref="BlockedException"/>: o worker (01-05) marca o run como <c>Failed</c> com erro claro e
/// <b>não</b> faz retry imediato (não adianta insistir sem recurso). O marker
/// <see cref="INonRetryableMessagingException"/> garante fault na 1ª falha em todos os níveis de
/// retry do MassTransit — a mensagem vai direto à <c>*_error</c> (DLQ).
/// </summary>
public abstract class ScrapeInfrastructureException(string message)
    : Exception(message), INonRetryableMessagingException;

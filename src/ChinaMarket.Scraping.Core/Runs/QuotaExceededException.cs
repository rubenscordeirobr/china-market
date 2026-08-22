using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// A quota diária de páginas da plataforma esgotou no meio do run (§5.1 C3). <b>Não</b> é falha:
/// o pipeline finaliza o run como <c>Succeeded</c> parcial ("quota diária atingida") e o consumer
/// não faz retry (<see cref="INonRetryableMessagingException"/> + <c>Ignore&lt;&gt;</c> em todos os
/// níveis de retry) — amanhã o cron recomeça.
/// </summary>
/// <param name="platform">Plataforma cuja quota esgotou.</param>
public sealed class QuotaExceededException(PlatformCode platform)
    : Exception($"Quota diária de páginas esgotada para {platform}."), INonRetryableMessagingException
{
    /// <summary>Plataforma cuja quota esgotou.</summary>
    public PlatformCode Platform { get; } = platform;
}

using ChinaMarket.Scraping.Core.Sessions;

namespace ChinaMarket.Scraping.Core.Proxies;

/// <summary>Regras puras (testáveis) de ajuste do <c>health_score</c> por desfecho de sessão.</summary>
public static class ProxyHealth
{
    /// <summary>
    /// Ok +2 (máx 100); Suspicious −10; NetworkError −15; Blocked −40 + quarentena
    /// (<see cref="ProxyOptions.QuarantineAfterBlock"/>). Score nunca fica negativo.
    /// </summary>
    public static (int Score, DateTimeOffset? BannedUntil) Apply(int score, SessionOutcome outcome, DateTimeOffset now, ProxyOptions opt) => outcome switch
    {
        SessionOutcome.Ok => (Math.Min(100, score + 2), null),
        SessionOutcome.Suspicious => (Math.Max(0, score - 10), null),
        SessionOutcome.NetworkError => (Math.Max(0, score - 15), null),
        SessionOutcome.Blocked => (Math.Max(0, score - 40), now.Add(opt.QuarantineAfterBlock)),
        _ => (score, null),
    };
}

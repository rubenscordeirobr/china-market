using StackExchange.Redis;

namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// Espelha o estado do breaker no Redis: sobrevive a restart e alimenta a tela de Operações.
/// A pausa dobra a cada reincidência: 30 → 60 → 120 min (teto — §5.1 E3).
/// </summary>
public static class DomainCircuitState
{
    /// <summary>Registra a abertura do breaker, dobrando a pausa conforme a reincidência.</summary>
    public static async Task OpenAsync(IConnectionMultiplexer redis, string domain, TimeSpan breakFor)
    {
        var db = redis.GetDatabase();
        var times = (int)await db.StringIncrementAsync($"circuit:{domain}:count");            // reincidência
        var effective = TimeSpan.FromTicks(breakFor.Ticks * (1L << Math.Min(times - 1, 2))); // 30 → 60 → 120 min
        await db.StringSetAsync($"circuit:{domain}:open_until",
            DateTimeOffset.UtcNow.Add(effective).ToUnixTimeSeconds(), effective);
        await db.KeyExpireAsync($"circuit:{domain}:count", TimeSpan.FromHours(24));
    }

    /// <summary>Fecha o breaker (remove o espelho).</summary>
    public static Task CloseAsync(IConnectionMultiplexer redis, string domain) =>
        redis.GetDatabase().KeyDeleteAsync($"circuit:{domain}:open_until");

    /// <summary>Até quando o domínio está pausado; <c>null</c> se o breaker está fechado.</summary>
    public static async Task<DateTimeOffset?> OpenUntilAsync(IConnectionMultiplexer redis, string domain)
    {
        var v = await redis.GetDatabase().StringGetAsync($"circuit:{domain}:open_until");
        return v.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)v) : null;
    }
}

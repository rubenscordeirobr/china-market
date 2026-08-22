using System.Globalization;
using ChinaMarket.Core.Enums;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Quota diária de páginas por plataforma no Redis (§5.1 C3), com chave por dia <b>BRT</b>
/// (<c>quota:{platform}:{yyyyMMdd}</c>, TTL 36 h) e janela horária plausível. Compartilhada por
/// todos os workers de scrape (01-05 e 02-04).
/// </summary>
/// <param name="redis">Multiplexer Redis.</param>
/// <param name="opt">Limites configurados.</param>
/// <param name="clock">Relógio injetável (testes controlam o dia/hora).</param>
public sealed class DailyQuota(IConnectionMultiplexer redis, IOptions<QuotaOptions> opt, TimeProvider clock)
{
    private static readonly TimeZoneInfo Brt = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    private string Key(PlatformCode p) =>
        $"quota:{p}:{TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Brt).ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    private int MaxFor(PlatformCode p) => opt.Value.MaxPagesPerDay.GetValueOrDefault(p.ToString(), int.MaxValue);

    /// <summary>
    /// Consome <paramref name="pages"/> páginas da quota do dia; ao estourar, faz rollback do
    /// incremento e devolve <c>false</c> (o chamador lança <see cref="QuotaExceededException"/>).
    /// </summary>
    public async Task<bool> TryConsumeAsync(PlatformCode p, int pages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var db = redis.GetDatabase();
        var key = Key(p);
        var total = await db.StringIncrementAsync(key, pages);
        if (total == pages)
            await db.KeyExpireAsync(key, TimeSpan.FromHours(36));
        if (total <= MaxFor(p))
            return true;
        await db.StringDecrementAsync(key, pages);
        return false;
    }

    /// <summary>Páginas ainda disponíveis hoje para a plataforma (0 quando esgotada).</summary>
    public async Task<int> RemainingAsync(PlatformCode p)
    {
        var v = await redis.GetDatabase().StringGetAsync(Key(p));
        var used = v.HasValue ? (long)v : 0L;
        var max = MaxFor(p);
        return (int)Math.Max(0, Math.Min(int.MaxValue, max - used));
    }

    /// <summary>Se o horário local (BRT) está dentro da janela plausível (§5.1 C3).</summary>
    public bool InAllowedWindow()
    {
        var h = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Brt).Hour;
        var w = opt.Value.AllowedWindowLocal;
        return h >= w.StartHour && h < w.EndHour;
    }
}

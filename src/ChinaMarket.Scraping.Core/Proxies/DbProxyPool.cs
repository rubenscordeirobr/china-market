using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Proxy = ChinaMarket.Core.Entities.Proxy;

namespace ChinaMarket.Scraping.Core.Proxies;

/// <summary>
/// Pool de proxies sobre Postgres + lock Redis: uma identidade = um IP (§5.3). Escolhe o melhor
/// <c>health_score</c> não banido, round-robin por <c>last_used_at</c>, e trava o IP em
/// <c>proxy:lease:{id}</c> para que dois workers nunca compartilhem o mesmo proxy.
/// </summary>
public sealed class DbProxyPool(
    IDbContextFactory<AppDbContext> factory,
    IConnectionMultiplexer redis,
    IOptions<ProxyOptions> opt,
    ChinaMarketMetrics metrics) : IProxyPool
{
    /// <inheritdoc />
    public async Task<Proxy?> LeaseAsync(string? country, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var q = db.Proxies.Where(p => p.HealthScore >= opt.Value.MinHealthToLease && (p.BannedUntil == null || p.BannedUntil < now));
        if (country is not null)
            q = q.Where(p => p.Country == country);

        var candidates = await q.OrderByDescending(p => p.HealthScore).ThenBy(p => p.LastUsedAt).Take(10).ToListAsync(ct);
        var rdb = redis.GetDatabase();
        foreach (var p in candidates)
        {
            // Lock leve evita dois workers com o mesmo IP ao mesmo tempo (identidade única por IP).
            if (await rdb.StringSetAsync($"proxy:lease:{p.Id}", "1", opt.Value.LeaseTtl, When.NotExists))
            {
                await db.Proxies.Where(x => x.Id == p.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, now), ct);
                p.LastUsedAt = now;
                return p;
            }
        }
        return null;
    }

    /// <inheritdoc />
    public async Task ReportAsync(int proxyId, SessionOutcome outcome, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.Proxies.FirstOrDefaultAsync(x => x.Id == proxyId, ct);
        if (p is null)
            return;

        (p.HealthScore, p.BannedUntil) = ProxyHealth.Apply(p.HealthScore, outcome, DateTimeOffset.UtcNow, opt.Value);
        await db.SaveChangesAsync(ct);
        await redis.GetDatabase().KeyDeleteAsync($"proxy:lease:{proxyId}");
        metrics.ProxyHealth.Record(p.HealthScore, new KeyValuePair<string, object?>("proxy", $"{p.Host}:{p.Port}"));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProxyHealthRow>> SnapshotAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Proxies.AsNoTracking()
            .OrderByDescending(p => p.HealthScore)
            .Select(p => new ProxyHealthRow(p.Id, p.Host, p.Port, p.Country, p.HealthScore, p.BannedUntil, p.LastUsedAt))
            .ToListAsync(ct);
    }
}

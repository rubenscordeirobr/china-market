using ChinaMarket.Core.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Job recorrente (hora em hora): recuperação gradual da saúde dos proxies não banidos
/// (<c>health_score = min(100, +5)</c>, spec 01-02 tarefa 2). Compensa penalidades pontuais para que
/// um proxy que teve um bloqueio isolado volte a ser elegível com o tempo.
/// </summary>
public sealed class ProxyHealthDecayJob(IDbContextFactory<AppDbContext> factory)
{
    /// <summary>Id do job recorrente no Hangfire.</summary>
    public const string JobId = "proxy-health-decay";

    /// <summary>Recupera +5 de health em todos os proxies fora de quarentena.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    [Queue("default")]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Proxies
            .Where(p => (p.BannedUntil == null || p.BannedUntil < now) && p.HealthScore < 100)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.HealthScore, x => Math.Min(100, x.HealthScore + 5)), ct);
    }
}

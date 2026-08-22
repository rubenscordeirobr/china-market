using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Ciclo de vida do <c>scrape_run</c> (spec 01-05, reutilizado por 02-04): idempotência
/// (<c>Pending→Running</c> via <c>ExecuteUpdateAsync</c> — só um consumidor vence), retomada de
/// runs stale, progresso e finalização (nunca cancelada) com publicação de
/// <see cref="ScrapeRunUpdated"/> no canal <see cref="ProgressChannels.Scrapes"/>.
/// </summary>
/// <param name="factory">Factory de contexto (contexto curto por método).</param>
/// <param name="pub">Publicador Redis Pub/Sub.</param>
/// <param name="clock">Relógio injetável (testes usam clock manual).</param>
/// <param name="log">Logger.</param>
public sealed class ScrapeRunTracker(
    IDbContextFactory<AppDbContext> factory,
    IProgressPublisher pub,
    TimeProvider clock,
    ILogger<ScrapeRunTracker> log)
{
    /// <summary>Idempotência: só quem conseguir mudar <c>Pending→Running</c> executa. Redelivery/duplicata recebe <c>false</c>.</summary>
    public async Task<bool> TryStartAsync(long runId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.ScrapeRuns
            .Where(r => r.Id == runId && r.Status == ScrapeRunStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, ScrapeRunStatus.Running)
                .SetProperty(r => r.StartedAt, clock.GetUtcNow()), ct);
        return rows == 1;
    }

    /// <summary>
    /// Run que caiu no meio (worker morreu): <c>Running</c> há mais que <paramref name="staleAfter"/>
    /// → assume de novo (reseta <c>StartedAt</c>); mais novo que isso → <c>false</c> (provável run
    /// vivo em outro worker; a mensagem é ack'ada como duplicata).
    /// </summary>
    public async Task<bool> TryResumeStaleAsync(long runId, TimeSpan staleAfter, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var limit = clock.GetUtcNow() - staleAfter;
        return await db.ScrapeRuns
            .Where(r => r.Id == runId && r.Status == ScrapeRunStatus.Running && r.StartedAt < limit)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.StartedAt, clock.GetUtcNow())
                .SetProperty(r => r.Error, "retomado após stale"), ct) == 1;
    }

    /// <summary>Espelha os contadores no banco e publica <see cref="ScrapeRunUpdated"/> (status <c>Running</c>).</summary>
    public async Task ProgressAsync(RunCounters c, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.ScrapeRuns.Where(r => r.Id == c.RunId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.ItemsFound, c.Found)
            .SetProperty(r => r.ItemsFailed, c.Failed)
            .SetProperty(r => r.BlocksDetected, c.Blocks), ct);
        await pub.PublishAsync(ProgressChannels.Scrapes,
            new ScrapeRunUpdated(c.RunId, c.JobId, c.Platform, ScrapeRunStatus.Running, c.Found, c.Failed, c.Blocks, clock.GetUtcNow()), ct);
    }

    /// <summary>
    /// Finaliza o run com <paramref name="status"/> e <paramref name="error"/> (truncado em 4000
    /// chars). Usa <see cref="CancellationToken.None"/> em tudo — a finalização nunca é cancelada,
    /// mesmo durante o SIGTERM (critério 8).
    /// </summary>
    public async Task FinishAsync(RunCounters c, ScrapeRunStatus status, string? error, CancellationToken ct)
    {
        _ = ct; // assinatura estável p/ chamadores; internamente a finalização é incancelável
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
        await db.ScrapeRuns.Where(r => r.Id == c.RunId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, status)
            .SetProperty(r => r.FinishedAt, clock.GetUtcNow())
            .SetProperty(r => r.Error, error == null ? null : error[..Math.Min(error.Length, 4000)])
            .SetProperty(r => r.ItemsFound, c.Found)
            .SetProperty(r => r.ItemsFailed, c.Failed)
            .SetProperty(r => r.BlocksDetected, c.Blocks), CancellationToken.None);
        await pub.PublishAsync(ProgressChannels.Scrapes,
            new ScrapeRunUpdated(c.RunId, c.JobId, c.Platform, status, c.Found, c.Failed, c.Blocks, clock.GetUtcNow()),
            CancellationToken.None);
        if (log.IsEnabled(LogLevel.Information))
            log.LogInformation("scrape_run {Run} {Status}: found={Found} failed={Failed} blocks={Blocks} {Error}",
                c.RunId, status, c.Found, c.Failed, c.Blocks, error);
    }
}

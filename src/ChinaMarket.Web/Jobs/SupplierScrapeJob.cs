using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using Hangfire;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Job recorrente (a cada 6 h): lê os <c>scrape_job</c> habilitados de fornecedores
/// (Rakumart/AliExpress) e publica um <see cref="ScrapeRequested"/> por job na fila.
/// </summary>
public sealed class SupplierScrapeJob(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, ILogger<SupplierScrapeJob> log)
{
    /// <summary>Id do job recorrente no Hangfire.</summary>
    public const string JobId = "scrape-suppliers";

    /// <summary>Publica os comandos de varredura de fornecedores.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public Task ExecuteAsync(CancellationToken ct) => ScrapeJobPublisher.PublishAsync(factory, bus, log, PlatformRole.Supplier, ct);
}

/// <summary>
/// Miolo compartilhado pelos jobs de scrape e pelo <c>ScrapeOpsService</c> (spec 01-05): cria o
/// <c>scrape_run</c> <c>Pending</c> <b>antes</b> de publicar e envia o <see cref="ScrapeRequested"/>
/// com <c>ScrapeRunId</c>/<c>Kind</c> + header <c>scrape-kind</c>.
/// </summary>
internal static class ScrapeJobPublisher
{
    public static async Task PublishAsync(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, ILogger log, PlatformRole role, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = await db.ScrapeJobs.AsNoTracking()
            .Include(j => j.Platform).Include(j => j.Category)
            .Where(j => j.Enabled && j.Platform.Role == role)
            .ToListAsync(ct);

        foreach (var j in jobs)
        {
            var runId = await PublishOneAsync(db, bus, j, ct);
            if (log.IsEnabled(LogLevel.Information))
                log.LogInformation("ScrapeRequested publicado: job={JobId} run={RunId} {Platform}/{Category}",
                    j.Id, runId, j.Platform.Code, j.Category?.Name);
        }
        if (jobs.Count == 0) log.LogWarning("Nenhum scrape_job habilitado para {Role}", role);
    }

    /// <summary>Cria o run <c>Pending</c>, publica a mensagem (idempotência do 01-05) e devolve o id do run.</summary>
    public static async Task<long> PublishOneAsync(AppDbContext db, IPublishEndpoint bus, ScrapeJob j, CancellationToken ct)
    {
        var run = new ScrapeRun { ScrapeJobId = j.Id, Status = ScrapeRunStatus.Pending };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var p = j.Params.RootElement;
        var msg = new ScrapeRequested(j.Id, j.Platform.Code, j.JobType, j.CategoryId,
            j.Category?.Keywords ?? [], Guid.NewGuid(), DateTimeOffset.UtcNow,
            run.Id,
            j.Platform.Role == PlatformRole.Supplier ? ScrapeKind.Supplier : ScrapeKind.Marketplace,
            p.TryGetProperty("maxPages", out var mp) ? mp.GetInt32() : null,
            p.TryGetProperty("maxItems", out var mi) ? mi.GetInt32() : null);
        await bus.Publish(msg, c => c.Headers.Set("scrape-kind", msg.Kind.ToString()), ct);
        return run.Id;
    }
}

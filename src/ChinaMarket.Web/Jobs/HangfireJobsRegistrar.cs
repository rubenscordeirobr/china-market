using ChinaMarket.Core.Fx;
using Hangfire;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Registra os jobs recorrentes no startup (arquitetura §1.1: fornecedores 6h, marketplaces 12h,
/// câmbio 15 min) no fuso America/Sao_Paulo e dispara uma cotação imediata.
/// </summary>
public sealed class HangfireJobsRegistrar(IRecurringJobManager jobs, IOptions<FxOptions> fx) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        var opts = new RecurringJobOptions { TimeZone = tz };

        jobs.AddOrUpdate<FxRateRefreshJob>(FxRateRefreshJob.JobId, "critical", j => j.ExecuteAsync(CancellationToken.None), fx.Value.RefreshCron, opts);
        jobs.AddOrUpdate<SupplierScrapeJob>(SupplierScrapeJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "0 */6 * * *", opts);
        jobs.AddOrUpdate<MarketplaceScrapeJob>(MarketplaceScrapeJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "0 */12 * * *", opts);
        jobs.AddOrUpdate<ProxyHealthDecayJob>(ProxyHealthDecayJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "0 * * * *", opts);
        // Manutenção Timescale de price_history (spec 01-06): 03:30 BRT, fora do pico de scraping
        jobs.AddOrUpdate<PriceHistoryMaintenanceJob>(PriceHistoryMaintenanceJob.JobId, "default", j => j.ExecuteAsync(CancellationToken.None), "30 3 * * *", opts);

        // Garante cotação logo na primeira subida
        jobs.Trigger(FxRateRefreshJob.JobId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

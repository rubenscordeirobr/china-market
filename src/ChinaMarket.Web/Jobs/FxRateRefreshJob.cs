using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Fx;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Job recorrente (fila <c>critical</c>, cron de <see cref="FxOptions.RefreshCron"/>): consulta a
/// AwesomeAPI, grava em <c>fx_rate</c> (dedupe por par + <c>create_date</c>) e atualiza o cache Redis.
/// </summary>
public sealed class FxRateRefreshJob(
    IFxQuoteSource source,
    IFxRateProvider provider,
    IDbContextFactory<AppDbContext> factory,
    ILogger<FxRateRefreshJob> log)
{
    /// <summary>Id do job recorrente no Hangfire.</summary>
    public const string JobId = "fx-rate-refresh";

    /// <summary>Executa uma atualização de câmbio (o token é injetado pelo Hangfire 1.8).</summary>
    [AutomaticRetry(Attempts = 2, DelaysInSeconds = [30, 120])]
    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    [Queue("critical")]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var quotes = await source.GetLatestAsync(ct);
        await using var db = await factory.CreateDbContextAsync(ct);

        foreach (var q in quotes)
        {
            // Npgsql só grava DateTimeOffset UTC em timestamptz; ToUniversalTime preserva o instante,
            // então o dedupe por (pair, captured_at) continua válido.
            var capturedAt = q.QuotedAt.ToUniversalTime();

            // Evita duplicar quando a API ainda não atualizou a cotação
            var exists = await db.FxRates.AnyAsync(f => f.Pair == q.Pair && f.CapturedAt == capturedAt, ct);
            if (!exists)
                db.FxRates.Add(new FxRate { Pair = q.Pair, Rate = q.Rate, Source = q.Source, CapturedAt = capturedAt });

            await provider.SetAsync(new FxRateSnapshot(q.Pair, q.Rate, capturedAt, q.Source), ct);
            if (log.IsEnabled(LogLevel.Information))
                log.LogInformation("FX {Pair} = {Rate} ({QuotedAt:u})", q.Pair, q.Rate, q.QuotedAt);
        }
        await db.SaveChangesAsync(ct);
    }
}

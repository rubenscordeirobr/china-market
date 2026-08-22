using ChinaMarket.Core.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Manutenção diária da hypertable <c>price_history</c> (spec 01-06 §5, arquitetura §7):
/// garante as políticas de compressão (30 d, criada no 00-03) e de retenção (configurável),
/// comprime manualmente chunks elegíveis que o policy ainda não pegou (útil após import/backfill)
/// e loga as estatísticas de compressão. Idempotente — <c>if_not_exists</c> em tudo.
/// </summary>
public sealed class PriceHistoryMaintenanceJob(
    IDbContextFactory<AppDbContext> factory,
    IOptions<RetentionOptions> options,
    ILogger<PriceHistoryMaintenanceJob> log)
{
    /// <summary>Id do job recorrente no Hangfire.</summary>
    public const string JobId = "price-history-maintenance";

    /// <summary>Executa a manutenção (03:30 BRT via <see cref="HangfireJobsRegistrar"/>).</summary>
    [DisableConcurrentExecution(600)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        var retentionDays = options.Value.PriceHistoryRetentionDays;
        await using var db = await factory.CreateDbContextAsync(ct);

        // 1) Garante as políticas (idempotente): compressão 30 d (00-03) e retenção configurável
        //    (padrão 365 d — §7 fala de 30 d comprimidos; manter 1 ano comprimido é barato).
        await db.Database.ExecuteSqlRawAsync(
            "SELECT add_compression_policy('price_history', INTERVAL '30 days', if_not_exists => TRUE);", ct);
        await db.Database.ExecuteSqlAsync(
            $"SELECT add_retention_policy('price_history', make_interval(days => {retentionDays}), if_not_exists => TRUE);", ct);

        // 2) Comprime manualmente chunks elegíveis (>30 d) que o policy ainda não pegou.
        //    coalesce: chunk já comprimido devolve NULL com if_not_compressed => TRUE.
        var compressed = await db.Database.SqlQuery<string>($"""
            SELECT coalesce(compress_chunk(c, if_not_compressed => TRUE)::text, '') AS "Value"
            FROM show_chunks('price_history', older_than => INTERVAL '30 days') c
            """).ToListAsync(ct);

        // 3) Estatísticas para log/Operações. Aliases em snake_case: a convenção do contexto
        //    (UseSnakeCaseNamingConvention) também se aplica aos tipos não mapeados do SqlQuery.
        var stats = await db.Database.SqlQuery<CompressionStat>($"""
            SELECT pg_size_pretty(before_compression_total_bytes) AS "before",
                   pg_size_pretty(after_compression_total_bytes) AS "after",
                   total_chunks::bigint AS "chunks",
                   number_compressed_chunks::bigint AS "compressed"
            FROM hypertable_compression_stats('price_history')
            """).FirstOrDefaultAsync(ct);

        if (log.IsEnabled(LogLevel.Information))
        {
            var compressedNow = compressed.Count(c => c.Length > 0);
            log.LogInformation(
                "price_history: {CompressedNow} chunks comprimidos agora; total {Chunks} ({CompressedChunks} comprimidos) {Before} → {After}; retenção {RetentionDays} d",
                compressedNow, stats?.Chunks, stats?.Compressed, stats?.Before, stats?.After, retentionDays);
        }
    }
}

/// <summary>Linha de <c>hypertable_compression_stats('price_history')</c>.</summary>
public sealed record CompressionStat(string? Before, string? After, long? Chunks, long? Compressed);

/// <summary>
/// Retenção de séries temporais (spec 01-06). Alteração só por Admin — <c>add_retention_policy</c>
/// apaga chunks inteiros de 7 dias e a perda é irreversível.
/// </summary>
public sealed class RetentionOptions
{
    /// <summary>Seção do appsettings.</summary>
    public const string Section = "Retention";

    /// <summary>Dias de retenção de <c>price_history</c> (padrão 365).</summary>
    public int PriceHistoryRetentionDays { get; init; } = 365;
}

using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Implementa <see cref="IScrapeProgress"/> (01-01): atualiza os <see cref="RunCounters"/> e
/// espelha/publica via <see cref="ScrapeRunTracker"/> a cada <paramref name="publishEvery"/> itens
/// (throttle do Pub/Sub) e <b>sempre</b> em bloqueio.
/// </summary>
/// <param name="c">Contadores do run.</param>
/// <param name="tracker">Tracker que espelha no banco e publica no Redis.</param>
/// <param name="publishEvery">Publica a cada N itens (default 10).</param>
public sealed class ScrapeProgressReporter(RunCounters c, ScrapeRunTracker tracker, int publishEvery = 10) : IScrapeProgress
{
    /// <inheritdoc />
    public async ValueTask ItemFoundAsync(CancellationToken ct)
    {
        if (c.IncFound() % publishEvery == 0)
            await tracker.ProgressAsync(c, ct);
    }

    /// <inheritdoc />
    public async ValueTask ItemFailedAsync(string reason, CancellationToken ct)
    {
        c.IncFailed();
        if ((c.Found + c.Failed) % publishEvery == 0)
            await tracker.ProgressAsync(c, ct);
    }

    /// <inheritdoc />
    public async ValueTask BlockDetectedAsync(BlockSignal signal, string url, CancellationToken ct)
    {
        c.IncBlocks();
        await tracker.ProgressAsync(c, ct);
    }
}

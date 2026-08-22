using ChinaMarket.Core.Enums;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Contadores em memória de um <c>scrape_run</c> (thread-safe via <see cref="Interlocked"/>),
/// espelhados no banco por <see cref="ScrapeRunTracker"/>. Compartilhado com 02-04.
/// </summary>
/// <param name="runId">Id do <c>scrape_run</c>.</param>
/// <param name="jobId">Id do <c>scrape_job</c> de origem.</param>
/// <param name="platform">Plataforma varrida.</param>
public sealed class RunCounters(long runId, int jobId, PlatformCode platform)
{
    /// <summary>Id do <c>scrape_run</c>.</summary>
    public long RunId => runId;

    /// <summary>Id do <c>scrape_job</c> de origem.</summary>
    public int JobId => jobId;

    /// <summary>Plataforma varrida.</summary>
    public PlatformCode Platform => platform;

    private int _found;
    private int _failed;
    private int _blocks;

    /// <summary>Itens coletados com sucesso.</summary>
    public int Found => _found;

    /// <summary>Itens com falha (parse/persistência).</summary>
    public int Failed => _failed;

    /// <summary>Bloqueios anti-bot detectados.</summary>
    public int Blocks => _blocks;

    /// <summary>Incrementa <see cref="Found"/> e devolve o novo valor.</summary>
    public int IncFound() => Interlocked.Increment(ref _found);

    /// <summary>Incrementa <see cref="Failed"/> e devolve o novo valor.</summary>
    public int IncFailed() => Interlocked.Increment(ref _failed);

    /// <summary>Incrementa <see cref="Blocks"/> e devolve o novo valor.</summary>
    public int IncBlocks() => Interlocked.Increment(ref _blocks);
}

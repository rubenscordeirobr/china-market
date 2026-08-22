using ChinaMarket.Scraping.Core.AntiBot;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>
/// Tudo que um scraper precisa para uma execução. Criado pelo worker (01-05) a partir do
/// <c>ScrapeRequested</c> + <c>BotSession</c> (01-02).
/// </summary>
/// <param name="ScrapeRunId">Id do <c>scrape_run</c> em andamento.</param>
/// <param name="CorrelationId">Correlação da mensagem <c>ScrapeRequested</c>.</param>
/// <param name="Browser">Context já com proxy, fingerprint e storageState (01-02).</param>
/// <param name="Keywords">Palavras-chave a pesquisar.</param>
/// <param name="CategoryId">Categoria alvo (opcional).</param>
/// <param name="Limits">Limites de execução (páginas, itens, duração).</param>
/// <param name="Progress">Callback para os contadores do <c>scrape_run</c>.</param>
public sealed record ScrapeContext(
    long ScrapeRunId,
    Guid CorrelationId,
    IBrowserContext Browser,
    IReadOnlyList<string> Keywords,
    int? CategoryId,
    ScrapeLimits Limits,
    IScrapeProgress Progress)
{
    /// <summary>Logger do run (default: <see cref="NullLogger.Instance"/>).</summary>
    public ILogger Logger { get; init; } = NullLogger.Instance;

    /// <summary>
    /// Orçamento de páginas do run (spec 01-05): cobrado pelo <see cref="PageVisit"/> a cada
    /// navegação (contador da sessão + quota diária). Nulo (default) = sem cobrança — preserva o
    /// comportamento dos testes de 01-03/01-04 que montam o contexto sem worker.
    /// </summary>
    public IPageBudget? Budget { get; init; }
}

/// <summary>Limites de uma execução de scraping.</summary>
/// <param name="MaxPagesPerKeyword">Máximo de páginas de busca por keyword.</param>
/// <param name="MaxItemsPerRun">Máximo de itens coletados por run.</param>
/// <param name="MaxDuration">Duração máxima; <c>default</c> = 45 min.</param>
public sealed record ScrapeLimits(int MaxPagesPerKeyword = 5, int MaxItemsPerRun = 500, TimeSpan MaxDuration = default)
{
    /// <summary>Duração máxima efetiva (45 min quando <see cref="MaxDuration"/> não é informada).</summary>
    public TimeSpan EffectiveMaxDuration => MaxDuration == default ? TimeSpan.FromMinutes(45) : MaxDuration;
}

/// <summary>Callback de progresso do run — alimenta os contadores do <c>scrape_run</c> (01-05).</summary>
public interface IScrapeProgress
{
    /// <summary>Um item foi raspado com sucesso.</summary>
    public ValueTask ItemFoundAsync(CancellationToken ct);

    /// <summary>Um item falhou (parse, dados incompletos etc.).</summary>
    public ValueTask ItemFailedAsync(string reason, CancellationToken ct);

    /// <summary>Um bloqueio foi detectado — incrementa <c>scrape_run.blocks_detected</c>.</summary>
    public ValueTask BlockDetectedAsync(BlockSignal signal, string url, CancellationToken ct);
}

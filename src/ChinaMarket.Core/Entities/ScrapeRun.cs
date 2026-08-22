using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Execução de um job de scraping, com contadores e erro. Tabela <c>scrape_run</c>.</summary>
public sealed class ScrapeRun
{
    public long Id { get; set; }
    public int ScrapeJobId { get; set; }
    public ScrapeRunStatus Status { get; set; } = ScrapeRunStatus.Pending;
    public int ItemsFound { get; set; }
    public int ItemsFailed { get; set; }
    public int BlocksDetected { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }

    public ScrapeJob Job { get; set; } = null!;
}

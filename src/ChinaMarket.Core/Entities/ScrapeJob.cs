using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Job de scraping agendado (cron) por plataforma/categoria. Tabela <c>scrape_job</c>.</summary>
public sealed class ScrapeJob
{
    public int Id { get; set; }
    public ScrapeJobType JobType { get; set; }
    public short PlatformId { get; set; }
    public int? CategoryId { get; set; }
    public string Cron { get; set; } = null!;
    public JsonDocument Params { get; set; } = JsonDocument.Parse("{}");
    public bool Enabled { get; set; } = true;

    public Platform Platform { get; set; } = null!;
    public Category? Category { get; set; }
    public ICollection<ScrapeRun> Runs { get; set; } = [];
}

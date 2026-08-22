namespace ChinaMarket.Core.Enums;

/// <summary>Status de uma execução de scraping (<c>scrape_run</c>). Persistido como texto.</summary>
public enum ScrapeRunStatus
{
    /// <summary>Execução criada, aguardando worker.</summary>
    Pending,

    /// <summary>Execução em andamento.</summary>
    Running,

    /// <summary>Concluída com sucesso.</summary>
    Succeeded,

    /// <summary>Concluída com erro.</summary>
    Failed,

    /// <summary>Interrompida por bloqueio anti-bot detectado.</summary>
    Blocked,
}

namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>
/// Desfecho de uma execução de scraping — resume o run para o worker (01-05) decidir o status do
/// <c>scrape_run</c> e a liberação da sessão (01-02).
/// </summary>
public enum ScrapeOutcome
{
    /// <summary>Coleta concluída sem bloqueio.</summary>
    Success,

    /// <summary>Coleta parcial: alguns itens falharam, mas o run terminou.</summary>
    PartialSuccess,

    /// <summary>Falha não relacionada a bloqueio (rede, crash do browser, parse em massa).</summary>
    Failed,

    /// <summary>Bloqueio detectado (<see cref="Resilience.BlockedException"/>).</summary>
    Blocked,

    /// <summary>Cancelado (shutdown do worker ou timeout do run).</summary>
    Cancelled,
}

using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>
/// Evento de progresso de uma execução de scraping (Redis Pub/Sub <c>scrapes:progress</c> →
/// SignalR <c>ScrapeHub</c>).
/// </summary>
/// <param name="RunId">Id do <c>scrape_run</c>.</param>
/// <param name="ScrapeJobId">Id do <c>scrape_job</c> de origem.</param>
/// <param name="Platform">Plataforma varrida.</param>
/// <param name="Status">Status corrente da execução.</param>
/// <param name="ItemsFound">Itens coletados até o momento.</param>
/// <param name="ItemsFailed">Itens com falha de parse/persistência.</param>
/// <param name="BlocksDetected">Bloqueios anti-bot detectados.</param>
/// <param name="At">Instante da atualização.</param>
public sealed record ScrapeRunUpdated(
    long RunId, int ScrapeJobId, PlatformCode Platform, ScrapeRunStatus Status,
    int ItemsFound, int ItemsFailed, int BlocksDetected, DateTimeOffset At);

using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using ChinaMarket.Web.Jobs;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace ChinaMarket.Web.Services;

/// <summary>Linha da tabela de runs da tela de Operações (projeção — componentes nunca guardam entidades).</summary>
/// <param name="Id">Id do <c>scrape_run</c>.</param>
/// <param name="ScrapeJobId">Id do <c>scrape_job</c>.</param>
/// <param name="Platform">Plataforma do job.</param>
/// <param name="Category">Categoria alvo (nulo em varredura sem categoria).</param>
/// <param name="Status">Status corrente.</param>
/// <param name="ItemsFound">Itens coletados.</param>
/// <param name="ItemsFailed">Itens com falha.</param>
/// <param name="BlocksDetected">Bloqueios detectados.</param>
/// <param name="StartedAt">Início.</param>
/// <param name="FinishedAt">Fim (nulo em andamento).</param>
/// <param name="Error">Erro/observação (tooltip mesmo em sucesso parcial).</param>
public sealed record ScrapeRunRow(
    long Id, int ScrapeJobId, PlatformCode Platform, string? Category, ScrapeRunStatus Status,
    int ItemsFound, int ItemsFailed, int BlocksDetected,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? Error);

/// <summary>Job de scrape para a tela de Operações ("Executar agora" por job — spec 01-05).</summary>
/// <param name="Id">Id do <c>scrape_job</c>.</param>
/// <param name="Platform">Plataforma.</param>
/// <param name="Category">Categoria alvo.</param>
/// <param name="Cron">Agenda do job.</param>
/// <param name="Enabled">Se o cron o dispara.</param>
public sealed record ScrapeJobRow(int Id, PlatformCode Platform, string? Category, string Cron, bool Enabled);

/// <summary>
/// Serviço de aplicação da tela de Operações (spec 01-05, §6): dispara um <c>scrape_job</c> sob
/// demanda (mesmo caminho do Hangfire: run <c>Pending</c> criado antes da publicação), lista runs
/// recentes e o estado dos circuit breakers por domínio.
/// </summary>
public sealed class ScrapeOpsService(
    IDbContextFactory<AppDbContext> factory,
    IPublishEndpoint bus,
    IConnectionMultiplexer redis)
{
    /// <summary>Cria o <c>scrape_run</c> <c>Pending</c>, publica o <c>ScrapeRequested</c> e devolve o id do run.</summary>
    public async Task<long> RunJobNowAsync(int jobId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.ScrapeJobs.AsNoTracking()
            .Include(j => j.Platform).Include(j => j.Category)
            .FirstAsync(j => j.Id == jobId, ct);
        return await ScrapeJobPublisher.PublishOneAsync(db, bus, job, ct);
    }

    /// <summary>Jobs cadastrados (habilitados ou não — o disparo manual ignora <c>enabled</c>).</summary>
    public async Task<IReadOnlyList<ScrapeJobRow>> GetJobsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScrapeJobs.AsNoTracking().OrderBy(j => j.Id)
            .Select(j => new ScrapeJobRow(j.Id, j.Platform.Code, j.Category != null ? j.Category.Name : null, j.Cron, j.Enabled))
            .ToListAsync(ct);
    }

    /// <summary>Últimos <paramref name="take"/> runs (mais novos primeiro), como DTOs imutáveis.</summary>
    public async Task<IReadOnlyList<ScrapeRunRow>> GetRecentRunsAsync(int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.ScrapeRuns.AsNoTracking().OrderByDescending(r => r.Id).Take(take)
            .Select(r => new ScrapeRunRow(r.Id, r.ScrapeJobId, r.Job.Platform.Code,
                r.Job.Category != null ? r.Job.Category.Name : null,
                r.Status, r.ItemsFound, r.ItemsFailed, r.BlocksDetected, r.StartedAt, r.FinishedAt, r.Error))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Estado dos circuit breakers por host das plataformas: host → aberto até (nulo = fechado).
    /// Lê as chaves <c>circuit:{host}:open_until</c> gravadas por <c>DomainCircuitState</c>
    /// (Scraping.Core) — contrato Redis estável; o Web não referencia o Scraping.Core para não
    /// arrastar Playwright para o app.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset?>> GetCircuitStatesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var hosts = await db.Platforms.AsNoTracking().Select(p => p.BaseUrl).ToListAsync(ct);

        var result = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var redisDb = redis.GetDatabase();
        foreach (var host in hosts.Select(u => new Uri(u).Host))
        {
            var v = await redisDb.StringGetAsync($"circuit:{host}:open_until");
            result[host] = v.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)v) : null;
        }
        return result;
    }
}

using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Polly.CircuitBreaker;
using StackExchange.Redis;

namespace ChinaMarket.Worker.Supplier.Pipeline;

/// <summary>
/// Pipeline real de um run de fornecedor (spec 01-05): pré-checks baratos (breaker por domínio,
/// janela horária, quota diária) → keywords → <c>AcquireAsync</c> → scraper → upsert item a item
/// (1 item ruim não derruba o run) → mapeamento de exceções em status/outcome → finalização
/// incancelável (<c>ReleaseAsync</c> + <c>FinishAsync</c> com <see cref="CancellationToken.None"/>).
/// </summary>
public sealed class SupplierPipeline(
    ScraperResolver scrapers,
    ISessionManager sessions,
    SupplierUpsertService upsert,
    ScrapeRunTracker tracker,
    DailyQuota quota,
    IConnectionMultiplexer redis,
    IDbContextFactory<AppDbContext> factory,
    IOptions<PipelineOptions> opt,
    ChinaMarketMetrics metrics,
    ILogger<SupplierPipeline> log)
{
    /// <summary>Executa o run da mensagem; o run já deve estar <c>Running</c> (consumer fez <c>TryStartAsync</c>).</summary>
    public async Task RunAsync(ScrapeRequested m, CancellationToken ct)
    {
        var counters = new RunCounters(m.ScrapeRunId, m.ScrapeJobId, m.Platform);
        var scraper = scrapers.For(m.Platform);
        var host = new Uri(await PlatformBaseUrlAsync(m.Platform, ct)).Host;

        // Pré-checks baratos: breaker aberto, janela horária, quota — sem abrir sessão/browser (critério 6)
        if (await DomainCircuitState.OpenUntilAsync(redis, host) is { } until && until > DateTimeOffset.UtcNow)
        {
            await tracker.FinishAsync(counters, ScrapeRunStatus.Blocked, $"circuit breaker aberto até {until:u}", ct);
            return;
        }

        if (!quota.InAllowedWindow())
        {
            await tracker.FinishAsync(counters, ScrapeRunStatus.Failed, "fora da janela horária permitida", ct);
            return;
        }

        if (await quota.RemainingAsync(m.Platform) == 0)
        {
            await tracker.FinishAsync(counters, ScrapeRunStatus.Succeeded, "quota diária já esgotada", ct);
            return;
        }

        var keywords = m.Keywords.Count > 0 ? m.Keywords : await CategoryKeywordsAsync(m.CategoryId, ct);
        if (keywords.Count == 0)
        {
            await tracker.FinishAsync(counters, ScrapeRunStatus.Failed, "sem keywords", ct);
            return;
        }

        BotSessionLease? lease = null;
        var outcome = SessionOutcome.Ok;
        string? error = null;
        var status = ScrapeRunStatus.Succeeded;
        try
        {
            lease = await sessions.AcquireAsync(m.Platform, SessionPurpose.Scrape, ct);
            var ctx = new ScrapeContext(m.ScrapeRunId, m.CorrelationId, lease.Context, keywords, m.CategoryId,
                new ScrapeLimits(m.MaxPages ?? opt.Value.DefaultMaxPages, m.MaxItems ?? opt.Value.DefaultMaxItems, opt.Value.MaxRunDuration),
                new ScrapeProgressReporter(counters, tracker))
            {
                Logger = log,
                // R2 (01-02): cada navegação via PageVisit incrementa o lease e consome a quota diária
                Budget = new SessionPageBudget(lease, quota),
            };

            await foreach (var dto in scraper.ScrapeAsync(ctx, ct).WithCancellation(ct))
            {
                try
                {
                    await upsert.UpsertAsync(dto, m.CategoryId, ct);
                }
                catch (DbUpdateException ex)
                {
                    // 1 item ruim não derruba o run
                    counters.IncFailed();
                    log.LogWarning(ex, "Upsert falhou para {Ext}", dto.ExternalId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = ScrapeRunStatus.Failed;
            error = "cancelado (shutdown)";
            outcome = SessionOutcome.Cancelled;
        }
        catch (BlockedException ex)
        {
            status = ScrapeRunStatus.Blocked;
            error = ex.Message;
            outcome = SessionOutcome.Blocked;
        }
        catch (BrokenCircuitException ex)
        {
            status = ScrapeRunStatus.Blocked;
            error = "circuit breaker: " + ex.Message;
            outcome = SessionOutcome.Suspicious;
        }
        catch (QuotaExceededException)
        {
            // Não é falha (§5.1 C3): o que já foi coletado fica; amanhã o cron recomeça
            status = ScrapeRunStatus.Succeeded;
            error = "quota diária atingida (parcial)";
        }
        catch (LocaleMismatchException ex)
        {
            status = ScrapeRunStatus.Failed;
            error = ex.Message;
            outcome = SessionOutcome.Suspicious;
        }
        catch (ScrapeInfrastructureException ex)
        {
            // Sem proxy/conta: Failed com erro claro e rethrow — o retry ignora (Ignore<>) e a mensagem vai à DLQ
            status = ScrapeRunStatus.Failed;
            error = ex.Message;
            outcome = SessionOutcome.NetworkError;
            throw;
        }
        catch (PlaywrightException ex)
        {
            status = ScrapeRunStatus.Failed;
            error = ex.Message;
            outcome = SessionOutcome.NetworkError;
        }
        catch (Exception ex)
        {
            status = ScrapeRunStatus.Failed;
            error = ex.ToString();
            outcome = SessionOutcome.Suspicious;
            log.LogError(ex, "Falha inesperada no run {Run}", m.ScrapeRunId);
        }
        finally
        {
            if (lease is not null)
                await sessions.ReleaseAsync(lease, outcome, CancellationToken.None);
            await tracker.FinishAsync(counters, status, error, CancellationToken.None);
            metrics.ScrapePages.Add(0);   // no-op: mantém o instrumento vivo; contagem real ocorre por página (01-01)
        }
    }

    private async Task<string> PlatformBaseUrlAsync(PlatformCode platform, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Platforms.AsNoTracking().Where(p => p.Code == platform).Select(p => p.BaseUrl).FirstAsync(ct);
    }

    private async Task<IReadOnlyList<string>> CategoryKeywordsAsync(int? categoryId, CancellationToken ct)
    {
        if (categoryId is null)
            return [];
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Categories.AsNoTracking().Where(c => c.Id == categoryId).Select(c => c.Keywords).FirstOrDefaultAsync(ct) ?? [];
    }
}

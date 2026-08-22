using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.Sessions;

namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Orçamento de páginas de produção (spec 01-05, resolve a pendência R2 de 01-02): a cada navegação
/// via <c>PageVisit</c>, incrementa o contador do lease (<see cref="BotSessionLease.IncrementRequests"/>
/// → <c>requests_count</c> no release, habilitando a rotação por <c>MaxRequestsPerSession</c>) e
/// consome 1 página da <see cref="DailyQuota"/>; quota esgotada → <see cref="QuotaExceededException"/>.
/// </summary>
/// <param name="lease">Lease da sessão em uso pelo run.</param>
/// <param name="quota">Quota diária por plataforma.</param>
public sealed class SessionPageBudget(BotSessionLease lease, DailyQuota quota) : IPageBudget
{
    /// <inheritdoc />
    public async ValueTask CountPageAsync(CancellationToken ct)
    {
        lease.IncrementRequests();
        if (!await quota.TryConsumeAsync(lease.Platform, 1, ct))
            throw new QuotaExceededException(lease.Platform);
    }
}

namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>
/// Orçamento de navegação de um run (spec 01-05): cobrado <b>uma vez por página navegada</b> pelo
/// <see cref="PageVisit"/> (overload que recebe o <see cref="ScrapeContext"/>). A implementação de
/// produção (<c>SessionPageBudget</c>) incrementa <c>BotSessionLease.RequestsCount</c> (rotação por
/// <c>MaxRequestsPerSession</c>, 01-02) e consome a quota diária por plataforma (§5.1 C3), lançando
/// <c>QuotaExceededException</c> ao estourar — o pipeline finaliza o run como sucesso parcial.
/// </summary>
public interface IPageBudget
{
    /// <summary>Cobra 1 página do orçamento; lança <c>QuotaExceededException</c> quando esgotado.</summary>
    public ValueTask CountPageAsync(CancellationToken ct);
}

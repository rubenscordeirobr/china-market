using ChinaMarket.Core.Enums;

namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>
/// Um scraper recebe um contexto (browser context pronto + keywords) e devolve itens tipados via stream.
/// Implementações concretas: <c>IRakumartScraper</c> (01-03), <c>IAliExpressScraper</c> (01-04) etc.
/// </summary>
/// <typeparam name="TResult">Tipo do item raspado (ex.: DTO de produto do fornecedor).</typeparam>
public interface IScraper<TResult>
{
    /// <summary>Plataforma alvo deste scraper.</summary>
    public PlatformCode Platform { get; }

    /// <summary>Executa a coleta e emite os itens conforme forem raspados.</summary>
    public IAsyncEnumerable<TResult> ScrapeAsync(ScrapeContext ctx, CancellationToken ct);
}

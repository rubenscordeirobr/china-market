namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>
/// Rate limit por domínio. Interface extraída para permitir um <c>InMemoryThrottle</c> nos testes
/// dos scrapers (01-07); a implementação de produção é <see cref="DomainThrottle"/> (Redis).
/// </summary>
public interface IDomainThrottle
{
    /// <summary>Bloqueia até haver um token para o domínio (espera com jitter entre tentativas).</summary>
    public Task WaitAsync(string domain, CancellationToken ct);

    /// <summary>Tenta consumir 1 token do bucket do domínio sem esperar.</summary>
    public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule);
}

using System.Collections.Concurrent;
using ChinaMarket.Scraping.Core.AntiBot;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// <see cref="IDomainThrottle"/> em memória para testes rápidos (spec 01-07): não dorme, não usa
/// Redis; conta as chamadas por domínio e permite negar tokens (<see cref="DenyTokens"/>) para
/// exercitar o caminho de espera dos scrapers.
/// </summary>
public sealed class InMemoryThrottle : IDomainThrottle
{
    private readonly ConcurrentDictionary<string, int> _waits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Quando <see langword="true"/>, <see cref="TryTakeTokenAsync"/> devolve sempre <c>false</c>.</summary>
    public bool DenyTokens { get; set; }

    /// <summary>Quantas vezes <see cref="WaitAsync"/> foi chamado para <paramref name="domain"/>.</summary>
    public int WaitCount(string domain) => _waits.GetValueOrDefault(domain);

    public Task WaitAsync(string domain, CancellationToken ct)
    {
        _waits.AddOrUpdate(domain, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }

    public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule) => Task.FromResult(!DenyTokens);
}

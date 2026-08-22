using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;

namespace ChinaMarket.UnitTests.Web.Catalog;

/// <summary>Fake de câmbio para o <c>CatalogService</c>: taxas fixas ou "sem cotação" (lança).</summary>
internal sealed class FakeFxRateProvider(Dictionary<Currency, decimal>? rates) : IFxRateProvider
{
    public Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default)
    {
        if (currency == Currency.BRL)
            return Task.FromResult(new FxRateSnapshot(FxPair.USDBRL, 1m, DateTimeOffset.UtcNow, "identity"));
        if (rates is not null && rates.TryGetValue(currency, out var rate))
            return Task.FromResult(new FxRateSnapshot(
                currency == Currency.USD ? FxPair.USDBRL : FxPair.CNYBRL, rate, DateTimeOffset.UtcNow, "fake"));
        throw new FxRateUnavailableException($"Sem cotação para {currency}");
    }

    public Task SetAsync(FxRateSnapshot snapshot, CancellationToken ct = default) => Task.CompletedTask;
}

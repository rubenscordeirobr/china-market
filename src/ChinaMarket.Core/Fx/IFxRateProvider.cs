using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Fx;

/// <summary>Cotação pronta para consumo (cache Redis ou banco), no formato usado por <c>MarginCalculator</c>/<c>OrderService</c>.</summary>
/// <param name="Pair">Par cambial de origem.</param>
/// <param name="Rate">Taxa moeda→BRL.</param>
/// <param name="CapturedAt">Instante de captura da cotação.</param>
/// <param name="Source">Fonte (<c>awesomeapi</c>, <c>identity</c> para BRL, etc.).</param>
public sealed record FxRateSnapshot(FxPair Pair, decimal Rate, DateTimeOffset CapturedAt, string Source);

/// <summary>Provedor de câmbio com cache Redis (TTL 15 min) e fallback ao banco (arquitetura §2.3).</summary>
public interface IFxRateProvider
{
    /// <summary>Taxa moeda→BRL. BRL retorna 1. Lança <see cref="FxRateUnavailableException"/> se não houver cotação fresca.</summary>
    public Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default);

    /// <summary>Atualiza o cache Redis com a cotação informada (chamado pelo <c>FxRateRefreshJob</c>).</summary>
    public Task SetAsync(FxRateSnapshot snapshot, CancellationToken ct = default);
}

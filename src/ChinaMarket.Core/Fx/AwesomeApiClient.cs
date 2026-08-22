using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using ChinaMarket.Core.Enums;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Core.Fx;

/// <summary>Cotação crua vinda da fonte externa (sem spread — o <c>MarginCalculator</c> aplica na fase 02).</summary>
/// <param name="Pair">Par cambial (USDBRL/CNYBRL).</param>
/// <param name="Rate">Valor de <c>bid</c> (cotação comercial).</param>
/// <param name="QuotedAt">Instante do <c>create_date</c> no fuso America/Sao_Paulo.</param>
/// <param name="Source">Identificador da fonte (ex.: <c>awesomeapi</c>).</param>
public sealed record FxQuote(FxPair Pair, decimal Rate, DateTimeOffset QuotedAt, string Source);

/// <summary>Fonte de cotações mais recentes (implementada pela AwesomeAPI; substituível em teste).</summary>
public interface IFxQuoteSource
{
    /// <summary>Busca as últimas cotações USD-BRL e CNY-BRL.</summary>
    public Task<IReadOnlyList<FxQuote>> GetLatestAsync(CancellationToken ct);
}

/// <summary>
/// Cliente da AwesomeAPI: <c>GET /json/last/USD-BRL,CNY-BRL</c> →
/// <c>{ "USDBRL": { "bid": "5.4321", "create_date": "2026-08-20 10:15:03", ... }, "CNYBRL": {...} }</c>.
/// </summary>
/// <remarks>
/// TODO (risco documentado no spec 00-08): CNY-BRL na AwesomeAPI é cruzada via USD; se o par faltar
/// na resposta, calcular <c>CNYBRL = USDBRL / USDCNY</c> como fallback (<c>/json/last/USD-BRL,USD-CNY</c>).
/// </remarks>
public sealed class AwesomeApiClient(HttpClient http, IOptions<FxOptions> options) : IFxQuoteSource
{
    private static readonly TimeZoneInfo Brt = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    /// <inheritdoc />
    public async Task<IReadOnlyList<FxQuote>> GetLatestAsync(CancellationToken ct)
    {
        var url = "/json/last/USD-BRL,CNY-BRL";
        if (!string.IsNullOrEmpty(options.Value.AwesomeApiToken)) url += $"?token={options.Value.AwesomeApiToken}";

        var payload = await http.GetFromJsonAsync<Dictionary<string, AwesomeQuote>>(url, ct)
                      ?? throw new InvalidOperationException("AwesomeAPI retornou corpo vazio");

        var result = new List<FxQuote>(2);
        foreach (var (key, q) in payload)
        {
            if (!Enum.TryParse<FxPair>(key, ignoreCase: true, out var pair)) continue;
            var rate = decimal.Parse(q.Bid, NumberStyles.Number, CultureInfo.InvariantCulture);
            var local = DateTime.ParseExact(q.CreateDate, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal);
            var quotedAt = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Brt.GetUtcOffset(local));
            result.Add(new FxQuote(pair, rate, quotedAt, "awesomeapi"));
        }
        if (result.Count == 0) throw new InvalidOperationException("AwesomeAPI não retornou USDBRL/CNYBRL");
        return result;
    }

    private sealed record AwesomeQuote(
        [property: JsonPropertyName("bid")] string Bid,
        [property: JsonPropertyName("create_date")] string CreateDate);
}

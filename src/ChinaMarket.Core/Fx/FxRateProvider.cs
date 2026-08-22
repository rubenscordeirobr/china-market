using System.Globalization;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ChinaMarket.Core.Fx;

/// <summary>
/// Implementação do <see cref="IFxRateProvider"/>: cache Redis (chave <c>fx:{pair}</c>, valor
/// <c>rate|unix|source</c>, TTL de <see cref="FxOptions.CacheTtl"/>) com fallback à última linha
/// de <c>fx_rate</c> respeitando <see cref="FxOptions.MaxStaleness"/>.
/// </summary>
public sealed class FxRateProvider(
    IConnectionMultiplexer redis,
    IDbContextFactory<AppDbContext> factory,
    IOptions<FxOptions> options,
    ILogger<FxRateProvider> log) : IFxRateProvider
{
    private static string Key(FxPair pair) => $"fx:{pair}";

    /// <inheritdoc />
    public async Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default)
    {
        if (currency == Currency.BRL)
            return new(FxPair.USDBRL, 1m, DateTimeOffset.UtcNow, "identity"); // Pair irrelevante para BRL

        var pair = ToPair(currency);
        var db = redis.GetDatabase();
        var cached = await db.StringGetAsync(Key(pair));
        if (cached.HasValue && TryParse(pair, cached.ToString(), out var snap)) return snap;

        // Fallback: última linha do banco
        await using var ctx = await factory.CreateDbContextAsync(ct);
        var last = await ctx.FxRates.AsNoTracking()
            .Where(f => f.Pair == pair)
            .OrderByDescending(f => f.CapturedAt)
            .Select(f => new FxRateSnapshot(f.Pair, f.Rate, f.CapturedAt, f.Source))
            .FirstOrDefaultAsync(ct);

        if (last is null || DateTimeOffset.UtcNow - last.CapturedAt > options.Value.MaxStaleness)
            throw new FxRateUnavailableException($"Sem cotação fresca para {pair} (última: {last?.CapturedAt:u})");

        log.LogWarning("Cache Redis vazio para {Pair}; usando banco ({CapturedAt:u})", pair, last.CapturedAt);
        await SetAsync(last, ct);
        return last;
    }

    /// <inheritdoc />
    public async Task SetAsync(FxRateSnapshot snapshot, CancellationToken ct = default)
    {
        var value = string.Join('|', snapshot.Rate.ToString(CultureInfo.InvariantCulture), snapshot.CapturedAt.ToUnixTimeSeconds(), snapshot.Source);
        await redis.GetDatabase().StringSetAsync(Key(snapshot.Pair), value, options.Value.CacheTtl);
    }

    private static FxPair ToPair(Currency c) => c switch
    {
        Currency.USD => FxPair.USDBRL,
        Currency.CNY => FxPair.CNYBRL,
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "Moeda sem par cambial"),
    };

    private static bool TryParse(FxPair pair, string raw, out FxRateSnapshot snap)
    {
        snap = default!;
        var parts = raw.Split('|');
        if (parts.Length != 3) return false;
        if (!decimal.TryParse(parts[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)) return false;
        if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)) return false;
        snap = new(pair, rate, DateTimeOffset.FromUnixTimeSeconds(unix), parts[2]);
        return true;
    }
}

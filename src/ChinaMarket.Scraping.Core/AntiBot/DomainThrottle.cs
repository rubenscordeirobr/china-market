using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>
/// Token bucket no Redis com script Lua atômico (§5.1 C1/§5.3). O bucket é <b>global por domínio</b>
/// (compartilhado por réplicas e pelos 3 workers). Se o Redis cair, o fallback local
/// (SemaphoreSlim + delay fixo de <c>1/RefillPerSec</c>) continua limitando — nunca deixa de limitar.
/// </summary>
public sealed class DomainThrottle(
    IConnectionMultiplexer redis,
    IOptions<ThrottleOptions> opt,
    ILogger<DomainThrottle> log) : IDomainThrottle
{
    // KEYS[1]=bucket key; ARGV[1]=capacity ARGV[2]=refill/s ARGV[3]=now(ms) ARGV[4]=tokens pedidos
    private const string Lua = """
        local b = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(b[1]); local ts = tonumber(b[2])
        local cap = tonumber(ARGV[1]); local rate = tonumber(ARGV[2]); local now = tonumber(ARGV[3]); local need = tonumber(ARGV[4])
        if tokens == nil then tokens = cap; ts = now end
        local delta = math.max(0, now - ts) / 1000.0
        tokens = math.min(cap, tokens + delta * rate)
        local allowed = 0
        if tokens >= need then tokens = tokens - need; allowed = 1 end
        redis.call('HSET', KEYS[1], 'tokens', tokens, 'ts', now)
        redis.call('PEXPIRE', KEYS[1], math.ceil(cap / rate * 1000) + 60000)
        return allowed
        """;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _localGates = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task WaitAsync(string domain, CancellationToken ct)
    {
        var rule = opt.Value.Domains.GetValueOrDefault(domain) ?? opt.Value.Default;
        while (true)
        {
            bool allowed;
            try
            {
                allowed = await TryTakeTokenAsync(domain, rule);
            }
            catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
            {
                log.LogWarning(ex,
                    "Redis indisponível para o throttle de {Domain}; aplicando fallback local (~{Rate} req/s)",
                    domain, rule.RefillPerSec);
                await FallbackWaitAsync(domain, rule, ct);
                return;
            }

            if (allowed)
                return;
            await Task.Delay(Random.Shared.Next(800, 2500), ct); // §5.3
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryTakeTokenAsync(string domain, BucketRule rule)
    {
        var db = redis.GetDatabase();
        var r = await db.ScriptEvaluateAsync(Lua, [new RedisKey($"throttle:{domain}")],
            [rule.Capacity, rule.RefillPerSec, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1]);
        return (int)r == 1;
    }

    /// <summary>Fallback local: serializa por domínio e impõe o intervalo médio da regra.</summary>
    private async Task FallbackWaitAsync(string domain, BucketRule rule, CancellationToken ct)
    {
        var gate = _localGates.GetOrAdd(domain, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.0 / Math.Max(rule.RefillPerSec, 0.01)), ct);
        }
        finally
        {
            gate.Release();
        }
    }
}

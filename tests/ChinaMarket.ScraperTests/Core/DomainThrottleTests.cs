using System.Diagnostics;
using ChinaMarket.Scraping.Core.AntiBot;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Collection(RedisCollection.Name)]
[Trait("Category", "ScrapingCore")]
public sealed class DomainThrottleTests(RedisFixture redis)
{
    private DomainThrottle Create(ThrottleOptions options, IConnectionMultiplexer? mux = null) =>
        new(mux ?? redis.Connection, Options.Create(options), NullLogger<DomainThrottle>.Instance);

    [Fact]
    public async Task Capacity_3_concede_3_tokens_imediatos_e_recarrega_apos_1s()
    {
        // Critério de aceite 1: Capacity=3, RefillPerSec=1 → 3 true, 2 false; após 1 s, true de novo
        var domain = $"x-{Guid.NewGuid():N}.test";
        var rule = new BucketRule(Capacity: 3, RefillPerSec: 1);
        var throttle = Create(new ThrottleOptions { Domains = { [domain] = rule } });

        var results = new List<bool>();
        for (var i = 0; i < 5; i++)
            results.Add(await throttle.TryTakeTokenAsync(domain, rule));

        results.Should().Equal(true, true, true, false, false);

        await Task.Delay(1100);
        (await throttle.TryTakeTokenAsync(domain, rule)).Should().BeTrue();
    }

    [Fact]
    public async Task Bucket_e_compartilhado_entre_instancias_no_mesmo_redis()
    {
        // Critério de aceite 2: duas instâncias (dois "processos") consomem o MESMO bucket
        var domain = $"y-{Guid.NewGuid():N}.test";
        var rule = new BucketRule(Capacity: 2, RefillPerSec: 0.1);
        var options = new ThrottleOptions { Domains = { [domain] = rule } };
        var a = Create(options);
        var b = Create(options);

        (await a.TryTakeTokenAsync(domain, rule)).Should().BeTrue();
        (await b.TryTakeTokenAsync(domain, rule)).Should().BeTrue();
        (await a.TryTakeTokenAsync(domain, rule)).Should().BeFalse("o burst de 2 já foi consumido pelo conjunto");
        (await b.TryTakeTokenAsync(domain, rule)).Should().BeFalse();
    }

    [Fact]
    public async Task Fallback_sem_redis_ainda_limita()
    {
        // Redis fora do ar (endpoint morto, abortConnect=false) → fallback local com delay fixo
        using var dead = await ConnectionMultiplexer.ConnectAsync(
            "localhost:59999,abortConnect=false,connectTimeout=250,syncTimeout=250,connectRetry=1");
        var rule = new BucketRule(Capacity: 1, RefillPerSec: 5); // fallback: ~200 ms por requisição
        var throttle = Create(new ThrottleOptions { Default = rule }, dead);

        var sw = Stopwatch.StartNew();
        await throttle.WaitAsync("fallback.test", CancellationToken.None);
        await throttle.WaitAsync("fallback.test", CancellationToken.None);
        sw.Stop();

        sw.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(350),
            "mesmo sem Redis o throttle deve impor ~1/RefillPerSec por requisição");
    }
}

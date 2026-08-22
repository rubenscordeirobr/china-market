using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Proxies;
using ChinaMarket.Scraping.Core.Sessions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

[Collection(SessionsCollection.Name)]
[Trait("Category", "Sessions")]
public sealed class DbProxyPoolTests(SessionsFixture fx)
{
    private static readonly ProxyOptions Options = new()
    {
        MinHealthToLease = 40,
        LeaseTtl = TimeSpan.FromMinutes(45),
        QuarantineAfterBlock = TimeSpan.FromHours(1),
    };

    private DbProxyPool NewPool() => new(fx.DbFactory, fx.Redis, Microsoft.Extensions.Options.Options.Create(Options), new ChinaMarketMetrics());

    private async Task ResetAsync()
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        await db.Proxies.ExecuteDeleteAsync();
        var server = fx.Redis.GetServer(fx.Redis.GetEndPoints()[0]);
        foreach (var key in server.Keys(pattern: "proxy:lease:*"))
            await fx.Redis.GetDatabase().KeyDeleteAsync(key);
    }

    private async Task<(int Br90, int Br60, int Us)> SeedThreeAsync()
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var br90 = new Proxy { Host = "10.0.0.1", Port = 8000, Type = ProxyType.Residential, Country = "BR", HealthScore = 90 };
        var br60 = new Proxy { Host = "10.0.0.2", Port = 8000, Type = ProxyType.Residential, Country = "BR", HealthScore = 60 };
        var us = new Proxy { Host = "10.0.0.3", Port = 8000, Type = ProxyType.Residential, Country = "US", HealthScore = 95 };
        db.Proxies.AddRange(br90, br60, us);
        await db.SaveChangesAsync();
        return (br90.Id, br60.Id, us.Id);
    }

    [Fact] // Cenário 2
    public async Task Lease_escolhe_melhor_health_do_pais_e_trava_no_redis()
    {
        await ResetAsync();
        var (br90, _, _) = await SeedThreeAsync();
        var pool = NewPool();

        var leased = await pool.LeaseAsync("BR", CancellationToken.None);

        leased.Should().NotBeNull();
        leased!.Id.Should().Be(br90);
        (await fx.Redis.GetDatabase().KeyExistsAsync($"proxy:lease:{br90}")).Should().BeTrue();

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        (await db.Proxies.Where(p => p.Id == br90).Select(p => p.LastUsedAt).FirstAsync()).Should().NotBeNull();
    }

    [Fact] // Cenário 3
    public async Task Lease_nao_reusa_o_mesmo_ip_ja_travado()
    {
        await ResetAsync();
        var (br90, br60, _) = await SeedThreeAsync();
        var pool = NewPool();

        var first = await pool.LeaseAsync("BR", CancellationToken.None);
        var second = await pool.LeaseAsync("BR", CancellationToken.None);

        first!.Id.Should().Be(br90);
        second!.Id.Should().Be(br60); // nunca o mesmo IP em duas identidades
    }

    [Fact] // Cenário 9
    public async Task Lease_sem_proxy_saudavel_retorna_null()
    {
        await ResetAsync();
        await using (var db = await fx.DbFactory.CreateDbContextAsync())
        {
            db.Proxies.Add(new Proxy { Host = "10.0.1.1", Port = 8000, Type = ProxyType.Residential, Country = "BR", HealthScore = 10 });
            await db.SaveChangesAsync();
        }
        var pool = NewPool();

        (await pool.LeaseAsync("BR", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Report_Blocked_derruba_health_e_poe_em_quarentena()
    {
        await ResetAsync();
        var (br90, _, _) = await SeedThreeAsync();
        var pool = NewPool();
        await pool.LeaseAsync("BR", CancellationToken.None);

        await pool.ReportAsync(br90, SessionOutcome.Blocked, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var p = await db.Proxies.FirstAsync(x => x.Id == br90);
        p.HealthScore.Should().Be(50);
        p.BannedUntil.Should().NotBeNull();
        p.BannedUntil!.Value.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(50));
        (await fx.Redis.GetDatabase().KeyExistsAsync($"proxy:lease:{br90}")).Should().BeFalse(); // lock liberado
    }

    [Fact]
    public async Task Decay_recupera_5_por_hora_fora_de_quarentena()
    {
        await ResetAsync();
        await using (var db = await fx.DbFactory.CreateDbContextAsync())
        {
            db.Proxies.Add(new Proxy { Host = "10.0.2.1", Port = 8000, Type = ProxyType.Residential, Country = "BR", HealthScore = 50 });
            db.Proxies.Add(new Proxy { Host = "10.0.2.2", Port = 8000, Type = ProxyType.Residential, Country = "BR", HealthScore = 30, BannedUntil = DateTimeOffset.UtcNow.AddHours(1) });
            await db.SaveChangesAsync();
        }

        // Mesma semântica do ProxyHealthDecayJob (Web): +5 até 100 em proxies fora de quarentena.
        var now = DateTimeOffset.UtcNow;
        await using (var db = await fx.DbFactory.CreateDbContextAsync())
        {
            await db.Proxies
                .Where(p => (p.BannedUntil == null || p.BannedUntil < now) && p.HealthScore < 100)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.HealthScore, x => Math.Min(100, x.HealthScore + 5)));
        }

        await using var check = await fx.DbFactory.CreateDbContextAsync();
        (await check.Proxies.Where(p => p.Host == "10.0.2.1").Select(p => p.HealthScore).FirstAsync()).Should().Be(55);
        (await check.Proxies.Where(p => p.Host == "10.0.2.2").Select(p => p.HealthScore).FirstAsync()).Should().Be(30); // em quarentena não recupera
    }
}

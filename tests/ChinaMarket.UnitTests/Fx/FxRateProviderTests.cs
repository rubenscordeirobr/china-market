using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.UnitTests.Web;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Fx;

/// <summary>
/// Cenários 4/5/6 do spec 00-08 contra Redis e Postgres reais (Testcontainers): cache hit,
/// fallback ao banco com repovoamento, <c>MaxStaleness</c>, BRL identidade e formato do valor.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Fx")]
public sealed class FxRateProviderTests(PostgresFixture pg, RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private TestDbContextFactory _factory = null!;

    public async Task InitializeAsync()
    {
        // Banco dedicado da suíte Fx (padrão TestDatabases): truncates não interferem nos testes de dados.
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "chinamarket_fx");
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<ChinaMarket.Core.Data.AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE fx_rate RESTART IDENTITY;");

        var cache = redis.Connection.GetDatabase();
        await cache.KeyDeleteAsync("fx:USDBRL");
        await cache.KeyDeleteAsync("fx:CNYBRL");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private FxRateProvider NewProvider() =>
        new(redis.Connection, _factory, Options.Create(new FxOptions()), NullLogger<FxRateProvider>.Instance);

    [Fact]
    public async Task Cache_hit_retorna_snapshot_do_redis_sem_precisar_do_banco()
    {
        // Banco permanece vazio: se o valor voltar, veio do cache.
        await redis.Connection.GetDatabase().StringSetAsync("fx:USDBRL", "5.4321|1755690903|awesomeapi");

        var snap = await NewProvider().GetAsync(Currency.USD);

        snap.Pair.Should().Be(FxPair.USDBRL);
        snap.Rate.Should().Be(5.4321m);
        snap.CapturedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1755690903));
        snap.Source.Should().Be("awesomeapi");
    }

    [Fact]
    public async Task Redis_vazio_faz_fallback_ao_banco_e_repovoa_o_cache()
    {
        var capturedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.FxRates.Add(new FxRate { Pair = FxPair.USDBRL, Rate = 5.30m, Source = "awesomeapi", CapturedAt = capturedAt });
            await db.SaveChangesAsync();
        }

        var snap = await NewProvider().GetAsync(Currency.USD);

        snap.Rate.Should().Be(5.30m);
        snap.Source.Should().Be("awesomeapi");

        var cache = redis.Connection.GetDatabase();
        var cached = await cache.StringGetAsync("fx:USDBRL");
        cached.HasValue.Should().BeTrue("o fallback deve repovoar o cache");
        var parts = cached.ToString().Split('|');
        parts.Should().HaveCount(3);
        decimal.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture).Should().Be(5.30m);
        long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture).Should().Be(capturedAt.ToUnixTimeSeconds());
        parts[2].Should().Be("awesomeapi");

        var ttl = await cache.KeyTimeToLiveAsync("fx:USDBRL");
        ttl.Should().NotBeNull().And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(15));
        ttl!.Value.Should().BePositive();
    }

    [Fact]
    public async Task Banco_com_cotacao_alem_do_MaxStaleness_lanca_FxRateUnavailable()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.FxRates.Add(new FxRate { Pair = FxPair.CNYBRL, Rate = 0.75m, Source = "awesomeapi", CapturedAt = DateTimeOffset.UtcNow.AddHours(-7) });
            await db.SaveChangesAsync();
        }

        var act = () => NewProvider().GetAsync(Currency.CNY);

        await act.Should().ThrowAsync<FxRateUnavailableException>().WithMessage("*CNYBRL*");
    }

    [Fact]
    public async Task Sem_cache_e_sem_banco_lanca_FxRateUnavailable()
    {
        var act = () => NewProvider().GetAsync(Currency.USD);

        await act.Should().ThrowAsync<FxRateUnavailableException>();
    }

    [Fact]
    public async Task BRL_retorna_1_sem_cache_nem_banco()
    {
        // Redis e fx_rate vazios: qualquer acesso a eles lançaria; BRL responde direto.
        var snap = await NewProvider().GetAsync(Currency.BRL);

        snap.Rate.Should().Be(1m);
        snap.Source.Should().Be("identity");
    }

    [Fact]
    public async Task SetAsync_grava_no_formato_rate_unix_source_com_ttl_de_15_min()
    {
        var snapshot = new FxRateSnapshot(FxPair.USDBRL, 5.4321m, DateTimeOffset.FromUnixTimeSeconds(1755690903), "awesomeapi");

        await NewProvider().SetAsync(snapshot);

        var cache = redis.Connection.GetDatabase();
        (await cache.StringGetAsync("fx:USDBRL")).ToString().Should().Be("5.4321|1755690903|awesomeapi");
        var ttl = await cache.KeyTimeToLiveAsync("fx:USDBRL");
        ttl.Should().NotBeNull().And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(15));
        ttl!.Value.Should().BePositive();
    }
}

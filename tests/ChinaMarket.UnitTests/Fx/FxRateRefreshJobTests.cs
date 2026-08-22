using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.UnitTests.Web;
using ChinaMarket.Web.Jobs;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Fx;

/// <summary>
/// <c>FxRateRefreshJob</c> com <see cref="IFxQuoteSource"/> substituído (NSubstitute) e Postgres real:
/// persiste as cotações, não duplica por (pair, captured_at) e sempre atualiza o cache via provider.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Fx")]
public sealed class FxRateRefreshJobTests(PostgresFixture pg) : IAsyncLifetime
{
    private TestDbContextFactory factory = null!;

    public async Task InitializeAsync()
    {
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "chinamarket_fx");
        factory = new TestDbContextFactory(new DbContextOptionsBuilder<ChinaMarket.Core.Data.AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

        await using var db = await factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE fx_rate RESTART IDENTITY;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Job_nao_duplica_cotacao_com_mesmo_create_date()
    {
        var source = Substitute.For<IFxQuoteSource>();
        var at = new DateTimeOffset(2026, 8, 20, 10, 15, 3, TimeSpan.FromHours(-3));
        source.GetLatestAsync(Arg.Any<CancellationToken>()).Returns([
            new FxQuote(FxPair.USDBRL, 5.4321m, at, "awesomeapi"),
            new FxQuote(FxPair.CNYBRL, 0.7512m, at, "awesomeapi")]);
        var provider = Substitute.For<IFxRateProvider>();
        var job = new FxRateRefreshJob(source, provider, factory, NullLogger<FxRateRefreshJob>.Instance);

        await job.ExecuteAsync(default);
        await job.ExecuteAsync(default);

        await using var db = await factory.CreateDbContextAsync();
        (await db.FxRates.CountAsync()).Should().Be(2);
        await provider.Received(4).SetAsync(Arg.Any<FxRateSnapshot>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Job_persiste_pares_com_source_awesomeapi_e_repovoa_o_cache()
    {
        var source = Substitute.For<IFxQuoteSource>();
        var at = new DateTimeOffset(2026, 8, 20, 11, 0, 0, TimeSpan.FromHours(-3));
        source.GetLatestAsync(Arg.Any<CancellationToken>()).Returns([
            new FxQuote(FxPair.USDBRL, 5.4321m, at, "awesomeapi"),
            new FxQuote(FxPair.CNYBRL, 0.7512m, at, "awesomeapi")]);
        var provider = Substitute.For<IFxRateProvider>();
        var job = new FxRateRefreshJob(source, provider, factory, NullLogger<FxRateRefreshJob>.Instance);

        await job.ExecuteAsync(default);

        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.FxRates.AsNoTracking().OrderBy(f => f.Pair).ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should().AllSatisfy(r =>
        {
            r.Source.Should().Be("awesomeapi");
            r.CapturedAt.Should().Be(at);
        });
        rows.Single(r => r.Pair == FxPair.USDBRL).Rate.Should().Be(5.4321m);
        rows.Single(r => r.Pair == FxPair.CNYBRL).Rate.Should().Be(0.7512m);

        await provider.Received(1).SetAsync(
            Arg.Is<FxRateSnapshot>(s => s.Pair == FxPair.USDBRL && s.Rate == 5.4321m && s.Source == "awesomeapi"),
            Arg.Any<CancellationToken>());
        await provider.Received(1).SetAsync(
            Arg.Is<FxRateSnapshot>(s => s.Pair == FxPair.CNYBRL && s.Rate == 0.7512m && s.Source == "awesomeapi"),
            Arg.Any<CancellationToken>());
    }
}

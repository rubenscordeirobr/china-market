using ChinaMarket.Core.Enums;
using ChinaMarket.ScraperTests.Core;
using ChinaMarket.ScraperTests.Pipeline;
using ChinaMarket.Scraping.Core.Runs;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.ScraperTests.Runs;

/// <summary>
/// <see cref="DailyQuota"/> no Redis (spec 01-05): consumo com rollback no estouro, chave por dia
/// <b>BRT</b> e janela horária plausível (§5.1 C3) — relógio manual no lugar do FakeTimeProvider
/// (pacote fora do CPM).
/// </summary>
[Collection(RedisCollection.Name)]
[Trait("Category", "Data")]
public sealed class DailyQuotaTests(RedisFixture redis)
{
    private DailyQuota Build(ManualClock clock, int maxRakumart) => new(
        redis.Connection,
        Options.Create(new QuotaOptions { MaxPagesPerDay = new(StringComparer.Ordinal) { ["Rakumart"] = maxRakumart } }),
        clock);

    [Fact]
    public async Task Consome_ate_o_limite_e_faz_rollback_no_estouro()
    {
        // 18:00 UTC = 15:00 BRT; data exclusiva deste teste isola a chave no Redis compartilhado
        var clock = new ManualClock(new DateTimeOffset(2040, 1, 10, 18, 0, 0, TimeSpan.Zero));
        var quota = Build(clock, maxRakumart: 3);

        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 2, CancellationToken.None)).Should().BeTrue();
        (await quota.RemainingAsync(PlatformCode.Rakumart)).Should().Be(1);

        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 2, CancellationToken.None))
            .Should().BeFalse("2 + 2 > 3");
        // Rollback: o estouro não consumiu nada — a página restante continua disponível
        (await quota.RemainingAsync(PlatformCode.Rakumart)).Should().Be(1);
        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 1, CancellationToken.None)).Should().BeTrue();
        (await quota.RemainingAsync(PlatformCode.Rakumart)).Should().Be(0);
    }

    [Fact]
    public async Task Chave_e_por_dia_BRT_a_quota_renasce_na_virada_local()
    {
        // 02:30 UTC = 23:30 BRT do dia ANTERIOR (UTC-3): ainda conta no dia local antigo
        var clock = new ManualClock(new DateTimeOffset(2041, 7, 2, 2, 30, 0, TimeSpan.Zero));
        var quota = Build(clock, maxRakumart: 1);

        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 1, CancellationToken.None)).Should().BeTrue();
        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 1, CancellationToken.None)).Should().BeFalse();

        clock.Now = clock.Now.AddHours(2);   // 04:30 UTC = 01:30 BRT → novo dia local, nova chave
        (await quota.TryConsumeAsync(PlatformCode.Rakumart, 1, CancellationToken.None)).Should().BeTrue();
    }

    [Theory]
    [InlineData(8, false)]    // 08:00 UTC = 05:00 BRT — antes da janela
    [InlineData(12, true)]    // 12:00 UTC = 09:00 BRT — dentro
    [InlineData(18, true)]    // 18:00 UTC = 15:00 BRT — dentro
    [InlineData(2, false)]    // 02:00 UTC = 23:00 BRT — fim (exclusivo) da janela 6–23
    public async Task Janela_horaria_6_23_BRT(int utcHour, bool expected)
    {
        var clock = new ManualClock(new DateTimeOffset(2042, 3, 5, utcHour, 0, 0, TimeSpan.Zero));
        var quota = Build(clock, maxRakumart: 10);

        quota.InAllowedWindow().Should().Be(expected);
        await Task.CompletedTask;
    }
}

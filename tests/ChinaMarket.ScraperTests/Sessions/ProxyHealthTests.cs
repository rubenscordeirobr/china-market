using ChinaMarket.Scraping.Core.Proxies;
using ChinaMarket.Scraping.Core.Sessions;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

[Trait("Category", "Sessions")]
public sealed class ProxyHealthTests
{
    private static readonly ProxyOptions Opt = new() { QuarantineAfterBlock = TimeSpan.FromHours(1) };
    private static readonly DateTimeOffset Now = new(2026, 8, 20, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(SessionOutcome.Ok, 50, 52, false)]
    [InlineData(SessionOutcome.Ok, 99, 100, false)]      // teto 100
    [InlineData(SessionOutcome.Ok, 100, 100, false)]
    [InlineData(SessionOutcome.Suspicious, 50, 40, false)]
    [InlineData(SessionOutcome.NetworkError, 50, 35, false)]
    [InlineData(SessionOutcome.Blocked, 50, 10, true)]
    [InlineData(SessionOutcome.Blocked, 20, 0, true)]    // piso 0
    [InlineData(SessionOutcome.Cancelled, 50, 50, false)]
    [InlineData(SessionOutcome.SessionExpired, 50, 50, false)]
    public void Apply_ajusta_score_e_quarentena(SessionOutcome outcome, int score, int expectedScore, bool expectBan)
    {
        var (newScore, bannedUntil) = ProxyHealth.Apply(score, outcome, Now, Opt);

        newScore.Should().Be(expectedScore);
        if (expectBan)
            bannedUntil.Should().Be(Now.AddHours(1));
        else
            bannedUntil.Should().BeNull();
    }
}

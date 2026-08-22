using ChinaMarket.Scraping.Core.AntiBot;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>O <see cref="InMemoryThrottle"/> (IDomainThrottle sem Redis, spec 01-07) não dorme e conta chamadas.</summary>
[Trait("Category", "ScrapingCore")]
public sealed class InMemoryThrottleTests
{
    [Fact]
    public async Task Nao_dorme_conta_waits_e_pode_negar_tokens()
    {
        var throttle = new InMemoryThrottle();

        await throttle.WaitAsync("www.rakumart.com.br", CancellationToken.None);
        await throttle.WaitAsync("www.rakumart.com.br", CancellationToken.None);
        throttle.WaitCount("www.rakumart.com.br").Should().Be(2);
        throttle.WaitCount("outro.site").Should().Be(0);

        (await throttle.TryTakeTokenAsync("x", new BucketRule(1, 1))).Should().BeTrue();
        throttle.DenyTokens = true;
        (await throttle.TryTakeTokenAsync("x", new BucketRule(1, 1))).Should().BeFalse();
    }
}

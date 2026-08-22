using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Resilience;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Polly.CircuitBreaker;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Collection(RedisCollection.Name)]
[Trait("Category", "ScrapingCore")]
public sealed class ScrapeResiliencePipelinesTests(RedisFixture redis)
{
    private ScrapeResiliencePipelines Create() =>
        new(redis.Connection, NullLogger<ScrapeResiliencePipelines>.Instance,
            retryBaseDelay: TimeSpan.FromMilliseconds(1));

    private static BlockedException Blocked(string domain) =>
        new(domain, BlockSignal.HardBlock, $"https://{domain}/", 429);

    [Fact]
    public async Task Breaker_abre_apos_5_BlockedException_e_espelha_no_Redis_com_dobra()
    {
        // Critério de aceite 5
        var domain = $"breaker-{Guid.NewGuid():N}.test";
        var pipeline = Create().For(domain);

        for (var i = 0; i < 5; i++)
        {
            var act = () => pipeline.ExecuteAsync(_ => throw Blocked(domain), CancellationToken.None).AsTask();
            await act.Should().ThrowAsync<BlockedException>();
        }

        var executed = false;
        var sixth = () => pipeline.ExecuteAsync(_ =>
        {
            executed = true;
            return ValueTask.CompletedTask;
        }, CancellationToken.None).AsTask();

        await sixth.Should().ThrowAsync<BrokenCircuitException>();
        executed.Should().BeFalse("com o breaker aberto a 6ª chamada não pode tocar o browser");

        var openUntil = await DomainCircuitState.OpenUntilAsync(redis.Connection, domain);
        openUntil.Should().NotBeNull();
        openUntil!.Value.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(30), TimeSpan.FromMinutes(2));

        // Reincidência: a próxima abertura dobra a pausa (30 → 60 min)
        await DomainCircuitState.OpenAsync(redis.Connection, domain, TimeSpan.FromMinutes(30));
        var second = await DomainCircuitState.OpenUntilAsync(redis.Connection, domain);
        second!.Value.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(60), TimeSpan.FromMinutes(2));

        // E a terceira, 120 min (teto §5.1 E3)
        await DomainCircuitState.OpenAsync(redis.Connection, domain, TimeSpan.FromMinutes(30));
        var third = await DomainCircuitState.OpenUntilAsync(redis.Connection, domain);
        third!.Value.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(120), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task PlaywrightException_faz_3_retries()
    {
        var domain = $"retry-{Guid.NewGuid():N}.test";
        var pipeline = Create().For(domain);

        var attempts = 0;
        var act = () => pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            throw new PlaywrightException("falha transitória simulada");
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<PlaywrightException>();
        attempts.Should().Be(4, "1 tentativa + 3 retries");
    }

    [Fact]
    public async Task BlockedException_nao_entra_no_retry()
    {
        var domain = $"noretry-{Guid.NewGuid():N}.test";
        var pipeline = Create().For(domain);

        var attempts = 0;
        var act = () => pipeline.ExecuteAsync(_ =>
        {
            attempts++;
            throw Blocked(domain);
        }, CancellationToken.None).AsTask();

        await act.Should().ThrowAsync<BlockedException>();
        attempts.Should().Be(1, "insistir num bloqueio só piora — a exceção sobe para o breaker");
    }
}

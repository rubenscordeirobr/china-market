using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using ChinaMarket.ScraperTests.Pipeline;
using ChinaMarket.Scraping.Core.Runs;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChinaMarket.ScraperTests.Runs;

/// <summary>
/// Idempotência e finalização do <see cref="ScrapeRunTracker"/> (spec 01-05): só um vencedor no
/// <c>Pending→Running</c>, retomada de stale respeitando a janela e truncamento do erro em 4000.
/// </summary>
[Collection(PipelineCollection.Name)]
[Trait("Category", "Data")]
public sealed class ScrapeRunTrackerTests(PipelineFixture fx)
{
    private (ScrapeRunTracker Tracker, CapturingProgressPublisher Pub, ManualClock Clock) Build()
    {
        var clock = new ManualClock(new DateTimeOffset(2033, 4, 1, 12, 0, 0, TimeSpan.Zero));
        var pub = new CapturingProgressPublisher();
        return (new ScrapeRunTracker(fx.DbFactory, pub, clock, NullLogger<ScrapeRunTracker>.Instance), pub, clock);
    }

    private async Task<long> CreateRunAsync(ScrapeRunStatus status, DateTimeOffset startedAt)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var run = new ScrapeRun { ScrapeJobId = 1, Status = status, StartedAt = startedAt };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    [Fact]
    public async Task TryStart_com_2_concorrentes_so_um_vence()
    {
        var (tracker, _, clock) = Build();
        var runId = await CreateRunAsync(ScrapeRunStatus.Pending, clock.Now);

        var results = await Task.WhenAll(
            tracker.TryStartAsync(runId, CancellationToken.None),
            tracker.TryStartAsync(runId, CancellationToken.None));

        results.Count(r => r).Should().Be(1);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        (await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).Status.Should().Be(ScrapeRunStatus.Running);
    }

    [Fact]
    public async Task TryResumeStale_respeita_a_janela_de_60_minutos()
    {
        var (tracker, _, clock) = Build();
        var stale = await CreateRunAsync(ScrapeRunStatus.Running, clock.Now - TimeSpan.FromMinutes(90));
        var fresh = await CreateRunAsync(ScrapeRunStatus.Running, clock.Now - TimeSpan.FromMinutes(10));

        (await tracker.TryResumeStaleAsync(stale, TimeSpan.FromMinutes(60), CancellationToken.None)).Should().BeTrue();
        (await tracker.TryResumeStaleAsync(fresh, TimeSpan.FromMinutes(60), CancellationToken.None))
            .Should().BeFalse("run recente provavelmente está vivo em outro worker");

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        (await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == stale)).Error.Should().Be("retomado após stale");
    }

    [Fact]
    public async Task Finish_trunca_error_em_4000_chars_e_publica_o_evento_final()
    {
        var (tracker, pub, clock) = Build();
        var runId = await CreateRunAsync(ScrapeRunStatus.Running, clock.Now);
        var counters = new RunCounters(runId, 1, PlatformCode.Rakumart);

        await tracker.FinishAsync(counters, ScrapeRunStatus.Failed, new string('x', 5000), CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var run = await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        run.Status.Should().Be(ScrapeRunStatus.Failed);
        run.Error!.Length.Should().Be(4000);
        run.FinishedAt.Should().NotBeNull();

        pub.Published.Should().ContainSingle(p => p.Channel == ProgressChannels.Scrapes
            && ((ScrapeRunUpdated)p.Message).RunId == runId
            && ((ScrapeRunUpdated)p.Message).Status == ScrapeRunStatus.Failed);
    }
}

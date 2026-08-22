using System.Runtime.CompilerServices;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Consumers;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Pipeline;

/// <summary>
/// Cenário 8 do spec 01-05: SIGTERM no meio do run (lifetime fake) → run <c>Failed</c> com
/// "cancelado (shutdown)", sessão liberada como <c>Cancelled</c> e finalização persistida
/// (FinishAsync/ReleaseAsync com <c>CancellationToken.None</c>).
/// </summary>
[Collection(PipelineCollection.Name)]
[Trait("Category", "Pipeline")]
public sealed class SupplierPipelineShutdownTests(PipelineFixture fx)
{
    [Fact]
    public async Task Cenario8_StopApplication_no_meio_do_run_finaliza_Failed_cancelado_e_libera_Cancelled()
    {
        var clock = new ManualClock(new DateTimeOffset(2032, 1, 5, 18, 0, 0, TimeSpan.Zero));
        var pub = new CapturingProgressPublisher();
        var tracker = new ScrapeRunTracker(fx.DbFactory, pub, clock, NullLogger<ScrapeRunTracker>.Instance);
        var sessions = new FakeSessionManager();
        var scraper = new FakeRakumartScraper();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scraper.Source = (_, ct) => WaitForever(started, ct);

        var pipeline = new SupplierPipeline(
            new ScraperResolver(scraper, new FakeAliExpressScraper()),
            sessions,
            new SupplierUpsertService(fx.DbFactory, new FakeFxRateProvider(), clock, NullLogger<SupplierUpsertService>.Instance),
            tracker,
            new DailyQuota(fx.Redis, Options.Create(new QuotaOptions()), clock),
            fx.Redis, fx.DbFactory, Options.Create(new PipelineOptions()),
            new ChinaMarketMetrics(), NullLogger<SupplierPipeline>.Instance);

        var lifetime = new FakeHostLifetime();
        var consumer = new SupplierScrapeConsumer(pipeline, tracker, lifetime, NullLogger<SupplierScrapeConsumer>.Instance);

        long runId;
        await using (var db = await fx.DbFactory.CreateDbContextAsync())
        {
            var run = new ScrapeRun { ScrapeJobId = 1, Status = ScrapeRunStatus.Pending, StartedAt = DateTimeOffset.UtcNow };
            db.ScrapeRuns.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var msg = new ScrapeRequested(1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, 3, ["fone"],
            Guid.NewGuid(), DateTimeOffset.UtcNow, runId, ScrapeKind.Supplier);
        var ctx = Substitute.For<ConsumeContext<ScrapeRequested>>();
        ctx.Message.Returns(msg);
        ctx.CancellationToken.Returns(CancellationToken.None);

        var consuming = consumer.Consume(ctx);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

        lifetime.StopApplication();   // SIGTERM
        await consuming.WaitAsync(TimeSpan.FromSeconds(20));   // ≤ ShutdownTimeout (90 s em produção)

        await using var db2 = await fx.DbFactory.CreateDbContextAsync();
        var finished = await db2.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        finished.Status.Should().Be(ScrapeRunStatus.Failed);
        finished.Error.Should().Be("cancelado (shutdown)");
        finished.FinishedAt.Should().NotBeNull();
        sessions.Releases.Should().ContainSingle().Which.Outcome.Should().Be(SessionOutcome.Cancelled);
    }

    private static async IAsyncEnumerable<SupplierProductDto> WaitForever(
        TaskCompletionSource started, [EnumeratorCancellation] CancellationToken ct)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }
}

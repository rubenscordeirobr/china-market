using System.Diagnostics;
using System.Runtime.CompilerServices;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Observability;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.ScraperTests.Pipeline;

/// <summary>
/// Cenários 4–7 do spec 01-05, com scraper/sessões fakes e Postgres/Redis reais (Testcontainers):
/// run completo com falhas parciais, bloqueio, breaker aberto e quota parcial.
/// </summary>
[Collection(PipelineCollection.Name)]
[Trait("Category", "Pipeline")]
public sealed class SupplierPipelineTests(PipelineFixture fx)
{
    private sealed record Harness(
        SupplierPipeline Pipeline,
        ScrapeRunTracker Tracker,
        CapturingProgressPublisher Pub,
        FakeSessionManager Sessions,
        FakeRakumartScraper Scraper,
        DailyQuota Quota);

    private Harness Build(ManualClock clock, QuotaOptions? quotaOptions = null)
    {
        var pub = new CapturingProgressPublisher();
        var tracker = new ScrapeRunTracker(fx.DbFactory, pub, clock, NullLogger<ScrapeRunTracker>.Instance);
        var quota = new DailyQuota(fx.Redis, Options.Create(quotaOptions ?? new QuotaOptions()), clock);
        var sessions = new FakeSessionManager();
        var scraper = new FakeRakumartScraper();
        var upsert = new ChinaMarket.Worker.Supplier.Pipeline.SupplierUpsertService(
            fx.DbFactory, new FakeFxRateProvider(), clock, NullLogger<ChinaMarket.Worker.Supplier.Pipeline.SupplierUpsertService>.Instance);
        var pipeline = new SupplierPipeline(
            new ScraperResolver(scraper, new FakeAliExpressScraper()),
            sessions, upsert, tracker, quota, fx.Redis, fx.DbFactory,
            Options.Create(new PipelineOptions()),
            new ChinaMarketMetrics(),
            NullLogger<SupplierPipeline>.Instance);
        return new(pipeline, tracker, pub, sessions, scraper, quota);
    }

    private async Task<long> CreateRunAsync(ScrapeRunStatus status)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var run = new ScrapeRun { ScrapeJobId = 1, Status = status, StartedAt = DateTimeOffset.UtcNow };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<ScrapeRun> GetRunAsync(long id)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        return await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private static ScrapeRequested Msg(long runId, string prefix) => new(
        1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, 3, [prefix],
        Guid.NewGuid(), DateTimeOffset.UtcNow, runId, ScrapeKind.Supplier);

    // 15:00 BRT (18:00 UTC) — dentro da janela; cada teste usa um dia distinto p/ isolar a quota no Redis
    private static ManualClock ClockAt(int dayOffset) =>
        new(new DateTimeOffset(2030, 3, 10, 18, 0, 0, TimeSpan.Zero).AddDays(dayOffset));

    [Fact]
    public async Task Cenario4_25_itens_e_3_falhas_viram_Succeeded_com_contadores_e_progresso()
    {
        var h = Build(ClockAt(0));
        var runId = await CreateRunAsync(ScrapeRunStatus.Running);
        h.Scraper.Source = (ctx, ct) => EmitWithFailures(ctx, 25, 3, "c4", ct);

        await h.Pipeline.RunAsync(Msg(runId, "c4"), CancellationToken.None);

        var run = await GetRunAsync(runId);
        run.Status.Should().Be(ScrapeRunStatus.Succeeded);
        run.ItemsFound.Should().Be(25);
        run.ItemsFailed.Should().Be(3);
        run.FinishedAt.Should().NotBeNull();

        // ScrapeRunUpdated ≥ 3× (a cada 10 itens + final) no canal scrapes:progress
        var updates = h.Pub.Published.Where(p => p.Channel == ProgressChannels.Scrapes)
            .Select(p => p.Message).OfType<ScrapeRunUpdated>().Where(u => u.RunId == runId).ToList();
        updates.Should().HaveCountGreaterThanOrEqualTo(3);
        updates[^1].Status.Should().Be(ScrapeRunStatus.Succeeded);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var productIds = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.ExternalId.StartsWith("c4-")).Select(p => p.Id).ToListAsync();
        productIds.Should().HaveCount(25);
        (await db.PriceHistory.AsNoTracking()
            .CountAsync(ph => ph.EntityType == PriceEntityType.SupplierProduct && productIds.Contains(ph.EntityId)))
            .Should().Be(25);

        h.Sessions.Releases.Should().ContainSingle().Which.Outcome.Should().Be(SessionOutcome.Ok);
    }

    [Fact]
    public async Task Cenario5_BlockedException_apos_5_itens_vira_Blocked_com_release_Blocked_sem_throw()
    {
        var h = Build(ClockAt(1));
        var runId = await CreateRunAsync(ScrapeRunStatus.Running);
        h.Scraper.Source = (ctx, ct) => EmitThenBlock(ctx, 5, "c5", ct);

        // Não lança: o consumer ack'a (mensagem não vai para retry)
        await h.Pipeline.RunAsync(Msg(runId, "c5"), CancellationToken.None);

        var run = await GetRunAsync(runId);
        run.Status.Should().Be(ScrapeRunStatus.Blocked);
        run.ItemsFound.Should().Be(5);
        run.BlocksDetected.Should().Be(1);
        run.Error.Should().Contain("HardBlock");
        h.Sessions.Releases.Should().ContainSingle().Which.Outcome.Should().Be(SessionOutcome.Blocked);
    }

    [Fact]
    public async Task Cenario6_breaker_aberto_finaliza_Blocked_em_menos_de_500ms_sem_Acquire()
    {
        var h = Build(ClockAt(2));
        var runId = await CreateRunAsync(ScrapeRunStatus.Running);
        const string host = "www.rakumart.com.br";
        try
        {
            await DomainCircuitState.OpenAsync(fx.Redis, host, TimeSpan.FromMinutes(30));

            var sw = Stopwatch.StartNew();
            await h.Pipeline.RunAsync(Msg(runId, "c6"), CancellationToken.None);
            sw.Stop();

            sw.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500));
            var run = await GetRunAsync(runId);
            run.Status.Should().Be(ScrapeRunStatus.Blocked);
            run.Error.Should().Contain("circuit breaker aberto");
            h.Sessions.AcquireCount.Should().Be(0);
            h.Scraper.Invocations.Should().Be(0);
        }
        finally
        {
            // Não vaza o breaker para os demais testes da collection
            await DomainCircuitState.CloseAsync(fx.Redis, host);
            await fx.Redis.GetDatabase().KeyDeleteAsync($"circuit:{host}:count");
        }
    }

    [Fact]
    public async Task Cenario7_quota_3_paginas_para_na_4a_com_Succeeded_parcial_e_itens_persistidos()
    {
        var h = Build(ClockAt(3), new QuotaOptions { MaxPagesPerDay = new(StringComparer.Ordinal) { ["Rakumart"] = 3 } });
        var runId = await CreateRunAsync(ScrapeRunStatus.Running);
        h.Scraper.Source = (ctx, ct) => EmitPerPage(ctx, 10, "c7", ct);

        await h.Pipeline.RunAsync(Msg(runId, "c7"), CancellationToken.None);

        var run = await GetRunAsync(runId);
        run.Status.Should().Be(ScrapeRunStatus.Succeeded);
        run.Error.Should().Be("quota diária atingida (parcial)");
        run.ItemsFound.Should().Be(3);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        (await db.SupplierProducts.AsNoTracking().CountAsync(p => p.ExternalId.StartsWith("c7-"))).Should().Be(3);

        // R2 (01-02): requests_count do lease refletiu as navegações (3 páginas ok + a 4ª que estourou)
        h.Sessions.LastLease!.RequestsDelta.Should().Be(4);
        h.Sessions.Releases.Should().ContainSingle().Which.Outcome.Should().Be(SessionOutcome.Ok);
    }

    private static async IAsyncEnumerable<SupplierProductDto> EmitWithFailures(
        ChinaMarket.Scraping.Core.Abstractions.ScrapeContext ctx, int found, int failed, string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 1; i <= found; i++)
        {
            await ctx.Progress.ItemFoundAsync(ct);
            yield return PipelineTestData.Dto($"{prefix}-{i:D3}");
        }
        for (var i = 1; i <= failed; i++)
            await ctx.Progress.ItemFailedAsync($"parse falhou {i}", ct);
    }

    private static async IAsyncEnumerable<SupplierProductDto> EmitThenBlock(
        ChinaMarket.Scraping.Core.Abstractions.ScrapeContext ctx, int found, string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 1; i <= found; i++)
        {
            await ctx.Progress.ItemFoundAsync(ct);
            yield return PipelineTestData.Dto($"{prefix}-{i:D3}");
        }
        var url = "https://www.rakumart.com.br/search?keyword=x";
        await ctx.Progress.BlockDetectedAsync(BlockSignal.HardBlock, url, ct);
        throw new BlockedException("www.rakumart.com.br", BlockSignal.HardBlock, url, 403);
    }

    /// <summary>Simula 1 página navegada por item: cobra o Budget (quota + lease) antes de emitir.</summary>
    private static async IAsyncEnumerable<SupplierProductDto> EmitPerPage(
        ChinaMarket.Scraping.Core.Abstractions.ScrapeContext ctx, int pages, string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 1; i <= pages; i++)
        {
            await ctx.Budget!.CountPageAsync(ct);   // 4ª página → QuotaExceededException
            await ctx.Progress.ItemFoundAsync(ct);
            yield return PipelineTestData.Dto($"{prefix}-{i:D3}");
        }
    }
}

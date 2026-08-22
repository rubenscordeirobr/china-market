using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Observability;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Consumers;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using FluentAssertions;
using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.Pipeline;

/// <summary>
/// Cenários 2 (duplicata), 3 (Kind=Marketplace ignorado) e 9 (sem proxy → Failed sem retry, fault)
/// do spec 01-05, com o consumer + definition REAIS no MassTransit TestHarness e fakes de
/// sessão/scraper por baixo.
/// </summary>
[Collection(PipelineCollection.Name)]
[Trait("Category", "Pipeline")]
public sealed class SupplierScrapeConsumerTests(PipelineFixture fx)
{
    private sealed record Env(
        ServiceProvider Provider,
        ITestHarness Harness,
        FakeSessionManager Sessions,
        FakeRakumartScraper Scraper) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await Provider.DisposeAsync();
        }
    }

    private async Task<Env> StartAsync()
    {
        var sessions = new FakeSessionManager();
        var scraper = new FakeRakumartScraper();
        var clock = new ManualClock(new DateTimeOffset(2031, 6, 2, 18, 0, 0, TimeSpan.Zero));

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(fx.DbFactory)
            .AddSingleton(fx.Redis)
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IProgressPublisher, CapturingProgressPublisher>()
            .AddSingleton(Options.Create(new QuotaOptions()))
            .AddSingleton(Options.Create(new PipelineOptions()))
            .AddSingleton<DailyQuota>()
            .AddSingleton<ScrapeRunTracker>()
            .AddSingleton<ISessionManager>(sessions)
            .AddSingleton<IRakumartScraper>(scraper)
            .AddSingleton<IAliExpressScraper>(new FakeAliExpressScraper())
            .AddSingleton<ChinaMarket.Core.Fx.IFxRateProvider, FakeFxRateProvider>()
            .AddSingleton<ChinaMarketMetrics>()
            .AddSingleton<IHostApplicationLifetime, FakeHostLifetime>()
            .AddScoped<SupplierUpsertService>()
            .AddScoped<SupplierPipeline>()
            .AddSingleton<ScraperResolver>()
            // Reproduz a configuração de PRODUÇÃO: além do endpoint real (definition), aplica os
            // filtros bus-level (retry exponencial + delayed redelivery + outbox) de
            // MassTransitExtensions — sem eles o Cenario9 passava aqui mas a mensagem nunca
            // chegava à *_error em produção (re-execução bus-level ack'ada como duplicata).
            .AddMassTransitTestHarness(x =>
            {
                x.AddConsumer<SupplierScrapeConsumer, SupplierScrapeConsumerDefinition>();
                x.UsingInMemory((ctx, cfg) =>
                {
                    cfg.UseChinaMarketBusResilience(ctx);
                    cfg.ConfigureEndpoints(ctx);
                });
            })
            .BuildServiceProvider(true);

        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        return new(services, harness, sessions, scraper);
    }

    private async Task<long> CreateRunAsync()
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var run = new ScrapeRun { ScrapeJobId = 1, Status = ScrapeRunStatus.Pending, StartedAt = DateTimeOffset.UtcNow };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<ScrapeRun> GetRunAsync(long id)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        return await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private static ScrapeRequested Msg(long runId, ScrapeKind kind = ScrapeKind.Supplier) => new(
        1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, 3, ["fone tws"],
        Guid.NewGuid(), DateTimeOffset.UtcNow, runId, kind);

    [Fact]
    public async Task Cenario2_mensagem_entregue_2x_executa_o_scraper_1x_e_ackeia_a_duplicata()
    {
        await using var env = await StartAsync();
        var runId = await CreateRunAsync();
        var msg = Msg(runId);

        await env.Harness.Bus.Publish(msg);
        await PipelineTestData.WaitUntilAsync(async () => (await GetRunAsync(runId)).Status == ScrapeRunStatus.Succeeded);

        await env.Harness.Bus.Publish(msg);   // redelivery/duplicata
        await PipelineTestData.WaitUntilAsync(async () =>
            await env.Harness.GetConsumerHarness<SupplierScrapeConsumer>().Consumed
                .SelectAsync<ScrapeRequested>().Count() >= 2);

        env.Scraper.Invocations.Should().Be(1, "a 2ª entrega é ack'ada como duplicata");
        (await GetRunAsync(runId)).Status.Should().Be(ScrapeRunStatus.Succeeded);
    }

    [Fact]
    public async Task Cenario3_Kind_Marketplace_e_ignorado_sem_criar_sessao()
    {
        await using var env = await StartAsync();
        var runId = await CreateRunAsync();

        await env.Harness.Bus.Publish(Msg(runId, ScrapeKind.Marketplace));
        (await env.Harness.GetConsumerHarness<SupplierScrapeConsumer>().Consumed.Any<ScrapeRequested>()).Should().BeTrue();

        env.Sessions.AcquireCount.Should().Be(0);
        env.Scraper.Invocations.Should().Be(0);
        (await GetRunAsync(runId)).Status.Should().Be(ScrapeRunStatus.Pending, "o run continua para o worker certo");
    }

    [Fact]
    public async Task Cenario9_NoProxyAvailable_finaliza_Failed_sem_retry_e_a_mensagem_faulta()
    {
        await using var env = await StartAsync();
        env.Sessions.ThrowOnAcquire = new NoProxyAvailableException(PlatformCode.Rakumart);
        var runId = await CreateRunAsync();

        await env.Harness.Bus.Publish(Msg(runId));
        await PipelineTestData.WaitUntilAsync(async () => (await GetRunAsync(runId)).Status == ScrapeRunStatus.Failed);

        var run = await GetRunAsync(runId);
        run.Error.Should().Contain("proxy");

        // Ignore<> em TODOS os níveis (endpoint + bus-level via INonRetryableMessagingException)
        // → fault na 1ª falha, publicado como Fault<ScrapeRequested> (produção: *_error/DLQ).
        (await env.Harness.GetConsumerHarness<SupplierScrapeConsumer>().Consumed
            .Any<ScrapeRequested>(x => x.Exception is not null)).Should().BeTrue();
        (await env.Harness.Published.Any<Fault<ScrapeRequested>>()).Should().BeTrue(
            "a 1ª falha deve faultar e ir à scrape.supplier_error, não virar redelivery ack'ada como duplicata");
        (await env.Harness.GetConsumerHarness<SupplierScrapeConsumer>().Consumed
            .SelectAsync<ScrapeRequested>().Count()).Should().Be(1,
            "o retry bus-level não pode re-executar o consumer para exceções com o marker");
        env.Sessions.AcquireCount.Should().Be(1, "sem retries");
    }
}

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using ChinaMarket.ScraperTests.Core;
using ChinaMarket.ScraperTests.Infrastructure;
using ChinaMarket.ScraperTests.Pipeline;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace ChinaMarket.ScraperTests.Integration;

/// <summary>
/// Ponta a ponta do Worker.Supplier (spec 01-07, tarefa 7) com a composição REAL de produção
/// (<c>WorkerStartup.Configure</c> via <see cref="WorkerHostFactory"/>) sobre Testcontainers
/// (Postgres/Timescale migrado + RabbitMQ + Redis): <c>ScrapeRequested</c> real → consumer real →
/// pipeline real → upsert real; só scraper/sessões/câmbio são fakes (sem browser).
/// </summary>
[Collection(InfraCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SupplierWorkerIntegrationTests(
    PostgresTimescaleFixture pg, RabbitMqFixture mq, RedisFixture redis) : IAsyncLifetime
{
    private readonly FakeRakumartScraper _scraper = new() { Source = TwelveCnyProducts };
    private readonly FakeSessionManager _sessions = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await pg.ResetAsync();
        _host = WorkerHostFactory.Create(pg.ConnectionString, mq.ConnectionString, redis.ConnectionString, services =>
        {
            services.RemoveAll<IRakumartScraper>();
            services.AddSingleton<IRakumartScraper>(_scraper);           // 12 DTOs em CNY, sem browser
            services.RemoveAll<ISessionManager>();
            services.AddSingleton<ISessionManager>(_sessions);           // context NSubstitute
            services.RemoveAll<IFxRateProvider>();
            services.AddSingleton<IFxRateProvider, FakeFxRateProvider>(); // CNY→BRL fixo 0.75
        });
        await _host.StartAsync();
    }

    public Task DisposeAsync() => _host.StopAsync();

    [Fact]
    public async Task ScrapeRequested_real_vira_12_produtos_12_price_history_e_evento_final_Succeeded()
    {
        var runId = await CreateRunAsync();
        var final = await PublishAndWaitFinalAsync(runId);

        final.Status.Should().Be(ScrapeRunStatus.Succeeded);
        final.ItemsFound.Should().Be(12);
        final.ItemsFailed.Should().Be(0);

        await using var db = await pg.Factory.CreateDbContextAsync();
        (await db.SupplierProducts.CountAsync()).Should().Be(12);

        var history = await db.PriceHistory.AsNoTracking()
            .Where(h => h.EntityType == PriceEntityType.SupplierProduct).ToListAsync();
        history.Should().HaveCount(12);
        history.Should().OnlyContain(h => h.PriceBrl == decimal.Round(h.Price * 0.75m, 2),
            "price_brl vem do câmbio fake CNY→BRL 0.75 aplicado pelo SupplierUpsertService");

        var run = await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == runId);
        run.Status.Should().Be(ScrapeRunStatus.Succeeded);
        run.FinishedAt.Should().NotBeNull();
        run.ItemsFound.Should().Be(12);

        _sessions.Releases.Should().ContainSingle("o lease é sempre devolvido na finalização");
    }

    [Fact]
    public async Task Mensagem_duplicada_nao_reprocessa()
    {
        var runId = await CreateRunAsync();
        var msg = Message(runId);

        var final = await PublishAndWaitFinalAsync(runId, msg);
        final.Status.Should().Be(ScrapeRunStatus.Succeeded);

        await _host.Services.GetRequiredService<IBus>().Publish(msg);   // redelivery/duplicata
        await Task.Delay(TimeSpan.FromSeconds(5));                      // tempo de sobra para o consumer ack'ar

        _scraper.Invocations.Should().Be(1, "a duplicata é ack'ada pelo guard de idempotência (TryStartAsync)");
        await using var db = await pg.Factory.CreateDbContextAsync();
        (await db.SupplierProducts.CountAsync()).Should().Be(12, "sem reprocessamento não há novos upserts");
        (await db.PriceHistory.CountAsync()).Should().Be(12, "duplicata não grava nova captura");
    }

    [Fact]
    public async Task Kind_Marketplace_e_ignorada_pela_fila_supplier()
    {
        var runId = await CreateRunAsync();

        await _host.Services.GetRequiredService<IBus>().Publish(Message(runId, ScrapeKind.Marketplace));
        await Task.Delay(TimeSpan.FromSeconds(4));

        _scraper.Invocations.Should().Be(0);
        _sessions.AcquireCount.Should().Be(0);
        await using var db = await pg.Factory.CreateDbContextAsync();
        (await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).Status
            .Should().Be(ScrapeRunStatus.Pending, "o run segue Pending para o worker de marketplace");
        (await db.SupplierProducts.CountAsync()).Should().Be(0);
    }

    // ---- helpers ----

    private static ScrapeRequested Message(long runId, ScrapeKind kind = ScrapeKind.Supplier) => new(
        1, PlatformCode.Rakumart, ScrapeJobType.SupplierCatalog, 3, ["fone tws"],
        Guid.NewGuid(), DateTimeOffset.UtcNow, runId, kind);

    private async Task<long> CreateRunAsync()
    {
        await using var db = await pg.Factory.CreateDbContextAsync();
        var run = new ScrapeRun { ScrapeJobId = 1, Status = ScrapeRunStatus.Pending, StartedAt = DateTimeOffset.UtcNow };
        db.ScrapeRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    /// <summary>Assina <c>scrapes:progress</c>, publica a mensagem e espera o evento final do run.</summary>
    private async Task<ScrapeRunUpdated> PublishAndWaitFinalAsync(long runId, ScrapeRequested? msg = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var received = new TaskCompletionSource<ScrapeRunUpdated>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _host.Services.GetRequiredService<IProgressSubscriber>().SubscribeAsync<ScrapeRunUpdated>(
            ProgressChannels.Scrapes,
            (e, _) =>
            {
                if (e.RunId == runId && e.Status != ScrapeRunStatus.Running && e.Status != ScrapeRunStatus.Pending)
                    received.TrySetResult(e);
                return Task.CompletedTask;
            },
            cts.Token);

        await _host.Services.GetRequiredService<IBus>().Publish(msg ?? Message(runId), cts.Token);
        return await received.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>12 DTOs em CNY (¥10,10 … ¥21,10) reportando progresso como um scraper real.</summary>
    private static async IAsyncEnumerable<SupplierProductDto> TwelveCnyProducts(
        ScrapeContext ctx, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 1; i <= 12; i++)
        {
            await ctx.Progress.ItemFoundAsync(ct);
            yield return new SupplierProductDto(
                PlatformCode.Rakumart,
                $"IT{i:D3}",
                $"https://www.rakumart.com.br/product/IT{i:D3}",
                $"Produto integração {i}",
                Currency.CNY,
                10m + i + 0.10m,
                PriceTiers: [],
                Moq: 1,
                WeightKg: null,
                ImageUrl: null,
                Images: [],
                Variants: [],
                Seller: null,
                SoldCount: null,
                ShippingEstimateBrl: null,
                InStock: true,
                Attributes: new JsonObject(),
                CapturedAt: DateTimeOffset.UtcNow);
        }
    }
}

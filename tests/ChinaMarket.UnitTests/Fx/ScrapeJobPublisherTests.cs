using ChinaMarket.Core.Data.Seed;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.UnitTests.Web;
using ChinaMarket.Web.Jobs;
using FluentAssertions;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Fx;

/// <summary>
/// Jobs de scrape sobre o seed do 00-08 (4 jobs, só Rakumart habilitado): o supplier publica
/// exatamente um <see cref="ScrapeRequested"/> e o marketplace não publica nada + warning.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Fx")]
public sealed class ScrapeJobPublisherTests(PostgresFixture pg) : IAsyncLifetime
{
    private TestDbContextFactory _factory = null!;

    public async Task InitializeAsync()
    {
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "chinamarket_fx");
        _factory = new TestDbContextFactory(new DbContextOptionsBuilder<ChinaMarket.Core.Data.AppDbContext>()
            .UseNpgsql(cs, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

        await using var db = await _factory.CreateDbContextAsync();
        await db.Database.MigrateAsync();

        // Replica o seed da migration SeedScrapeJobs de forma determinística (ids 1-4 após RESTART IDENTITY).
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE scrape_job RESTART IDENTITY CASCADE;");
        db.ScrapeJobs.AddRange(
            new ScrapeJob { JobType = ScrapeJobType.SupplierCatalog, PlatformId = 1, CategoryId = 3, Cron = "0 */6 * * *", Enabled = true, Params = System.Text.Json.JsonDocument.Parse("{\"maxPages\":5}") },
            new ScrapeJob { JobType = ScrapeJobType.SupplierCatalog, PlatformId = 2, CategoryId = 3, Cron = "0 */6 * * *", Enabled = false, Params = System.Text.Json.JsonDocument.Parse("{\"maxPages\":5}") },
            new ScrapeJob { JobType = ScrapeJobType.MarketplaceSearch, PlatformId = 3, CategoryId = 3, Cron = "0 */12 * * *", Enabled = false },
            new ScrapeJob { JobType = ScrapeJobType.MarketplaceSearch, PlatformId = 4, CategoryId = 3, Cron = "0 */12 * * *", Enabled = false });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SupplierScrapeJob_cria_scrape_run_Pending_antes_e_publica_um_ScrapeRequested_do_Rakumart()
    {
        var bus = Substitute.For<IPublishEndpoint>();
        var job = new SupplierScrapeJob(_factory, bus, NullLogger<SupplierScrapeJob>.Instance);

        await job.ExecuteAsync(CancellationToken.None);

        // Critério 1 do spec 01-05: o run Pending existe antes da publicação e a mensagem o referencia
        await using var db = await _factory.CreateDbContextAsync();
        var run = await db.ScrapeRuns.AsNoTracking().SingleAsync(r => r.ScrapeJobId == 1);
        run.Status.Should().Be(ScrapeRunStatus.Pending);

        var expectedKeywords = CategorySeed.Data.Single(c => c.Id == 3).Keywords;
        await bus.Received(1).Publish(Arg.Is<ScrapeRequested>(m =>
            m.ScrapeJobId == 1 &&
            m.Platform == PlatformCode.Rakumart &&
            m.JobType == ScrapeJobType.SupplierCatalog &&
            m.CategoryId == 3 &&
            m.ScrapeRunId == run.Id &&
            m.Kind == ScrapeKind.Supplier &&
            m.MaxPages == 5 &&
            m.Keywords.SequenceEqual(expectedKeywords)),
            Arg.Any<IPipe<PublishContext<ScrapeRequested>>>(), Arg.Any<CancellationToken>());
        bus.ReceivedCalls().Should().HaveCount(1, "o job do AliExpress está desabilitado no seed");
    }

    [Fact]
    public async Task MarketplaceScrapeJob_sem_habilitados_nao_publica_e_loga_warning()
    {
        var bus = Substitute.For<IPublishEndpoint>();
        var logger = new CollectingLogger<MarketplaceScrapeJob>();
        var job = new MarketplaceScrapeJob(_factory, bus, logger);

        await job.ExecuteAsync(CancellationToken.None);

        bus.ReceivedCalls().Should().BeEmpty();
        logger.Warnings.Should().ContainSingle(m => m.Contains("Marketplace", StringComparison.Ordinal));
    }

    private sealed class CollectingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<string> Warnings =>
            [.. _entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)];

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Add((logLevel, formatter(state, exception)));
    }
}

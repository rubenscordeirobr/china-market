using System.Globalization;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.Rakumart;

/// <summary>
/// Testes do fluxo do scraper com Chromium real e <c>RouteAsync</c> servindo fixtures —
/// SEM internet: toda requisição é interceptada e respondida localmente.
/// </summary>
[Trait("Category", "Browser")]
public sealed class RakumartScraperTests : IAsyncLifetime
{
    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;

    private sealed class NoopThrottle : IDomainThrottle
    {
        public Task WaitAsync(string domain, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule) => Task.FromResult(true);
    }

    public async Task InitializeAsync()
    {
        _pw = await Playwright.CreateAsync();
        _browser = await _pw.Chromium.LaunchAsync(new() { Headless = true });
    }

    public async Task DisposeAsync()
    {
        await _browser.DisposeAsync();
        _pw.Dispose();
    }

    private static RakumartScraper CreateScraper(ChinaMarketMetrics metrics, string traceDir) => new(
        new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")),
        new PageVisit(new NoopThrottle(), new BlockDetector(Options.Create(new BlockDetectorOptions())), metrics),
        new ScrapeResiliencePipelines(
            Substitute.For<IConnectionMultiplexer>(),
            NullLogger<ScrapeResiliencePipelines>.Instance,
            TimeSpan.FromMilliseconds(1)),
        new RakumartParser(),
        Options.Create(new RakumartOptions()),
        Options.Create(new BrowserOptions { TraceDir = traceDir }),
        metrics,
        NullLogger<RakumartScraper>.Instance);

    private static string SearchJson(params string[] ids) =>
        "{\"code\":0,\"data\":{\"result\":[" + string.Join(',', ids.Select((id, i) =>
            $"{{\"goods_id\":\"{id}\",\"title\":\"produto {id}\",\"price\":\"{(10 + i).ToString(CultureInfo.InvariantCulture)}.50\",\"imgUrl\":\"https://cdn.rakumart.com.br/{id}.jpg\"}}")) + "]}}";

    private const string SearchPageHtml = """
        <!DOCTYPE html><html lang="pt-BR"><body>
        <ul class="goods-list"></ul>
        <script>
          const kw = new URLSearchParams(location.search).get('keyword') ?? 'x';
          fetch('/api/goods/search?keyword=' + encodeURIComponent(kw));
        </script>
        </body></html>
        """;

    private static readonly string HomeHtml =
        "<!DOCTYPE html><html lang=\"pt-BR\"><body><h1>Rakumart</h1><input type=\"search\" placeholder=\"Pesquisar\">"
        + new string('x', 2500) + "</body></html>";

    /// <summary>Registra as rotas (fallback primeiro — o Playwright testa da última para a primeira).</summary>
    private static async Task RouteAllAsync(
        IBrowserContext context, Func<string, string> searchJsonByKeyword, Func<IRoute, Task> productHandler)
    {
        await context.RouteAsync("**/*", r => r.FulfillAsync(new() { ContentType = "text/html", Body = HomeHtml }));
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath == "/search",
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = SearchPageHtml }));
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.StartsWith("/api/", StringComparison.Ordinal),
            r =>
            {
                var keyword = new Uri(r.Request.Url).Query.Contains("kw2", StringComparison.Ordinal) ? "kw2" : "kw1";
                return r.FulfillAsync(new() { ContentType = "application/json", Body = searchJsonByKeyword(keyword) });
            });
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.StartsWith("/product/", StringComparison.Ordinal), productHandler);
    }

    [Fact]
    public async Task Duas_keywords_emitem_itens_unicos_e_respeitam_MaxItemsPerRun()
    {
        // Critério de aceite 8: kw1 → P1..P4, kw2 → P3..P6 (interseção P3,P4); MaxItemsPerRun=5
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        var traceDir = Path.Combine(Path.GetTempPath(), "chinamarket-tests", Guid.NewGuid().ToString("N"));
        var productHtml = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "rakumart", "product_with-variants.html"));

        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(
            context,
            kw => kw == "kw1" ? SearchJson("P1", "P2", "P3", "P4") : SearchJson("P3", "P4", "P5", "P6"),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = productHtml }));

        var progress = Substitute.For<IScrapeProgress>();
        var ctx = new ScrapeContext(
            ScrapeRunId: 1, CorrelationId: Guid.NewGuid(), Browser: context,
            Keywords: ["kw1", "kw2"], CategoryId: null,
            Limits: new ScrapeLimits(MaxPagesPerKeyword: 1, MaxItemsPerRun: 5), Progress: progress);

        var scraper = CreateScraper(metrics, traceDir);
        var items = await scraper.ScrapeAsync(ctx, CancellationToken.None).ToListAsync();

        items.Should().HaveCount(5, "MaxItemsPerRun=5 corta o 6º item (P6)");
        items.Select(i => i.ExternalId).Should().OnlyHaveUniqueItems("P3/P4 não podem repetir entre keywords")
            .And.BeEquivalentTo("P1", "P2", "P3", "P4", "P5");
        await progress.Received(5).ItemFoundAsync(Arg.Any<CancellationToken>());
        await progress.DidNotReceiveWithAnyArgs().ItemFailedAsync(default!, default);
        await progress.DidNotReceiveWithAnyArgs().BlockDetectedAsync(default, default!, default);
    }

    [Fact]
    public async Task ParseException_conta_ItemFailed_e_grava_html_e_screenshot_no_TraceDir()
    {
        // DoD 01-03: artefatos de falha (html + screenshot) em TraceDir/{runId}/ quando ParseException
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        var traceDir = Path.Combine(Path.GetTempPath(), "chinamarket-tests", Guid.NewGuid().ToString("N"));
        var invalidHtml = File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "rakumart", "invalid_product_no-title.html"));

        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(
            context,
            _ => SearchJson("P1"),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = invalidHtml }));

        var progress = Substitute.For<IScrapeProgress>();
        var ctx = new ScrapeContext(
            ScrapeRunId: 3, CorrelationId: Guid.NewGuid(), Browser: context,
            Keywords: ["kw1"], CategoryId: null,
            Limits: new ScrapeLimits(MaxPagesPerKeyword: 1, MaxItemsPerRun: 10), Progress: progress);

        var scraper = CreateScraper(metrics, traceDir);
        var items = await scraper.ScrapeAsync(ctx, CancellationToken.None).ToListAsync();

        items.Should().BeEmpty("produto sem título não vira DTO");
        await progress.Received(1).ItemFailedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await progress.DidNotReceiveWithAnyArgs().ItemFoundAsync(default);

        var runDir = Path.Combine(traceDir, "3");
        Directory.Exists(runDir).Should().BeTrue("artefatos vão para TraceDir/{runId}/");
        Directory.GetFiles(runDir, "*.html").Should().ContainSingle("o html da página que falhou é gravado");
        Directory.GetFiles(runDir, "*.png").Should().ContainSingle("o screenshot da página que falhou é gravado");
    }

    [Fact]
    public async Task Produto_403_sobe_BlockedException_e_reporta_BlockDetected_uma_vez()
    {
        // Critério de aceite 9
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        var traceDir = Path.Combine(Path.GetTempPath(), "chinamarket-tests", Guid.NewGuid().ToString("N"));

        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(
            context,
            _ => SearchJson("P1"),
            r => r.FulfillAsync(new() { Status = 403, ContentType = "text/html", Body = "<html><body>Forbidden</body></html>" }));

        var progress = Substitute.For<IScrapeProgress>();
        var ctx = new ScrapeContext(
            ScrapeRunId: 2, CorrelationId: Guid.NewGuid(), Browser: context,
            Keywords: ["kw1"], CategoryId: null,
            Limits: new ScrapeLimits(MaxPagesPerKeyword: 1, MaxItemsPerRun: 10), Progress: progress);

        var scraper = CreateScraper(metrics, traceDir);
        var act = async () => await scraper.ScrapeAsync(ctx, CancellationToken.None).ToListAsync();

        (await act.Should().ThrowAsync<BlockedException>()).Which.Signal.Should().Be(BlockSignal.HardBlock);
        await progress.Received(1).BlockDetectedAsync(BlockSignal.HardBlock, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await progress.DidNotReceiveWithAnyArgs().ItemFoundAsync(default);
    }
}

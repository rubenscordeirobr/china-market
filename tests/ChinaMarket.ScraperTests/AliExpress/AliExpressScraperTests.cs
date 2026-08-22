using System.Diagnostics.Metrics;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.AntiBot.Captcha;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Resilience;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using StackExchange.Redis;
using Xunit;

namespace ChinaMarket.ScraperTests.AliExpress;

/// <summary>
/// Fluxo do scraper com Chromium real e <c>RouteAsync</c> servindo fixtures — SEM internet.
/// Critérios 2 (USD → LocaleMismatch), 5 (ships-from via mtop), 6/7 (slider CAPTCHA) e 8 (estáticos
/// abortados) do spec 01-04.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AliExpressScraperTests : IAsyncLifetime
{
    private IPlaywright _pw = null!;
    private IBrowser _browser = null!;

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

    private sealed class NoopThrottle : IDomainThrottle
    {
        public Task WaitAsync(string domain, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule) => Task.FromResult(true);
    }

    /// <summary>Solver "humano" de teste: espera o desafio sumir da página (cenário 7), sem banco.</summary>
    private sealed class PollingHumanSolver(string challengeCss) : ICaptchaSolver
    {
        public string Name => "human";

        public async Task<CaptchaResult> SolveAsync(CaptchaChallenge challenge, IPage page, CancellationToken ct)
        {
            var until = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(100, ct);
                if (!await page.Locator(challengeCss).First.IsVisibleAsync())
                    return new CaptchaResult(true, Name);
            }

            return new CaptchaResult(false, Name, Error: "timeout de teste");
        }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "aliexpress", name));

    private static AliExpressScraper CreateScraper(
        ChinaMarketMetrics metrics, AliExpressOptions? options = null, ICaptchaSolver[]? solvers = null)
    {
        var traceDir = Path.Combine(Path.GetTempPath(), "chinamarket-tests", Guid.NewGuid().ToString("N"));
        var opt = Options.Create(options ?? new AliExpressOptions());
        var handler = new SliderCaptchaHandler(
            solvers ?? [new NoopCaptchaSolver()],
            metrics,
            Options.Create(new BrowserOptions { TraceDir = traceDir }),
            NullLogger<SliderCaptchaHandler>.Instance);
        return new AliExpressScraper(
            new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")),
            new PageVisit(new NoopThrottle(), new BlockDetector(Options.Create(new BlockDetectorOptions())), metrics),
            new ScrapeResiliencePipelines(
                Substitute.For<IConnectionMultiplexer>(),
                NullLogger<ScrapeResiliencePipelines>.Instance,
                TimeSpan.FromMilliseconds(1)),
            new AliExpressParser(opt),
            handler,
            opt,
            metrics,
            NullLogger<AliExpressScraper>.Instance);
    }

    /// <summary>Busca de 1 card só (cenários de CAPTCHA — evita re-tentar 42 produtos bloqueados).</summary>
    private const string SingleCardSearchJson =
        """
        {"mods":{"itemList":{"content":[{"productId":1005006123400001,
        "title":{"displayTitle":"Fone TWS Bluetooth 5.3"},
        "prices":{"salePrice":{"minPrice":39.9,"currency":"BRL"}},
        "image":{"imgUrl":"//ae01.alicdn.com/kf/tws-01.jpg"},
        "trade":{"tradeDesc":"87 vendidos"}}]}}}
        """;

    /// <summary>Página de busca sintética: dispara a XHR <c>/fn/search-pc/index</c> que o scraper intercepta.</summary>
    private static readonly string SearchPageHtml =
        """
        <!DOCTYPE html><html lang="pt-BR"><body>
        <div data-product-id="1005006123400001">Fone TWS</div>
        <img src="/assets/img/banner.png" alt="banner">
        <script>fetch('/fn/search-pc/index?searchText=fone-tws&page=1');</script>
        </body></html>
        """ + new string(' ', 2500);

    /// <summary>Registra as rotas (fallback primeiro — o Playwright testa da última para a primeira).</summary>
    private static async Task RouteAllAsync(IBrowserContext context, string searchJson, Func<IRoute, Task> productHandler)
    {
        await context.RouteAsync("**/*", r => r.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<!DOCTYPE html><html><body>fallback</body></html>" + new string(' ', 2500),
        }));
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.StartsWith("/w/", StringComparison.Ordinal),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = SearchPageHtml }));
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.Contains("/fn/search-pc/index", StringComparison.Ordinal),
            r => r.FulfillAsync(new() { ContentType = "application/json", Body = searchJson }));
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.StartsWith("/item/", StringComparison.Ordinal),
            productHandler);
        await context.RouteAsync(
            url => new Uri(url).AbsolutePath.StartsWith("/mtop.aliexpress.pdp.pc.query", StringComparison.Ordinal),
            r => r.FulfillAsync(new() { ContentType = "application/json", Body = Fixture("mtop_shipsfrom_brasil.json") }));
    }

    private static ScrapeContext Context(IBrowserContext browser, IScrapeProgress progress, int maxItems = 1) => new(
        ScrapeRunId: 41, CorrelationId: Guid.NewGuid(), Browser: browser,
        Keywords: ["fone tws"], CategoryId: null,
        Limits: new ScrapeLimits(MaxPagesPerKeyword: 1, MaxItemsPerRun: maxItems), Progress: progress);

    [Fact]
    public async Task Busca_em_USD_lanca_LocaleMismatch_antes_de_emitir_qualquer_item()
    {
        // Critério de aceite 2: cookie de locale não pegou → falha cedo, sem poluir preços
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(context, Fixture("search_fone-tws_usd.xhr.json"),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = Fixture("product_tws_multi-sku.html") }));

        var progress = Substitute.For<IScrapeProgress>();
        var scraper = CreateScraper(metrics);

        var act = async () => await scraper.ScrapeAsync(Context(context, progress), CancellationToken.None).ToListAsync();

        (await act.Should().ThrowAsync<LocaleMismatchException>()).Which.Currency.Should().Be("USD");
        await progress.DidNotReceiveWithAnyArgs().ItemFoundAsync(default);
    }

    [Fact]
    public async Task ShipsFrom_preferido_Brasil_clica_e_aplica_o_recalculo_do_mtop()
    {
        // Critério de aceite 5
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(context, Fixture("search_fone-tws.xhr.json"),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = Fixture("product_tws_multi-sku.html") }));

        var progress = Substitute.For<IScrapeProgress>();
        var scraper = CreateScraper(metrics, new AliExpressOptions { PreferredShipsFrom = "Brasil" });

        var items = await scraper.ScrapeAsync(Context(context, progress), CancellationToken.None).ToListAsync();

        var dto = items.Should().ContainSingle().Subject;
        dto.ShipsFrom.Should().Be("Brasil");
        dto.Price.Should().Be(119.90m, "preço vem do recálculo mtop, não do JSON embutido");
        dto.Variants.Should().HaveCount(3).And.OnlyContain(v => v.Options["Enviar de"] == "Brasil");
        dto.Attributes["shipsFrom"]!.GetValue<string>().Should().Be("Brasil");
        dto.Attributes["deliveryDaysMax"]!.GetValue<int>().Should().Be(9);
        await progress.Received(1).ItemFoundAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Captcha_sem_solver_sobe_BlockedException_e_reporta_BlockDetected()
    {
        // Critério de aceite 6 (a metade da fila humana com banco fica no teste Category=Data)
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(context, SingleCardSearchJson,
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = Fixture("captcha_slider.html") }));

        var progress = Substitute.For<IScrapeProgress>();
        var scraper = CreateScraper(metrics, solvers: [new NoopCaptchaSolver()]);

        var act = async () => await scraper.ScrapeAsync(Context(context, progress), CancellationToken.None).ToListAsync();

        (await act.Should().ThrowAsync<BlockedException>()).Which.Signal.Should().Be(BlockSignal.Captcha);
        await progress.Received(1).BlockDetectedAsync(BlockSignal.Captcha, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await progress.DidNotReceiveWithAnyArgs().ItemFoundAsync(default);
    }

    [Fact]
    public async Task Captcha_que_some_durante_a_espera_e_resolvido_e_o_run_continua()
    {
        // Critério de aceite 7: o dialog da fixture se remove após ~600 ms (humano resolveu)
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        long solvedByHuman = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ChinaMarketMetrics.MeterName && instrument.Name == "chinamarket.scrape.captchas")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "solver" && (string?)tag.Value == "human")
                    Interlocked.Add(ref solvedByHuman, value);
            }
        });
        listener.Start();

        await using var context = await _browser.NewContextAsync();
        await RouteAllAsync(context, SingleCardSearchJson,
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = Fixture("captcha_slider.html") }));

        var progress = Substitute.For<IScrapeProgress>();
        var scraper = CreateScraper(metrics,
            solvers: [new NoopCaptchaSolver(), new PollingHumanSolver(new CaptchaOptions().ChallengeCss)]);

        var items = await scraper.ScrapeAsync(Context(context, progress), CancellationToken.None).ToListAsync();

        items.Should().BeEmpty("o item do CAPTCHA volta no próximo run; a sessão não insiste");
        listener.RecordObservableInstruments();
        Interlocked.Read(ref solvedByHuman).Should().Be(1, "CaptchasSolved{solver=human} +1");
        await progress.DidNotReceiveWithAnyArgs().BlockDetectedAsync(default, default!, default);
    }

    [Fact]
    public async Task Recursos_estaticos_png_e_woff_sao_abortados_pelo_RouteAsync_da_pagina()
    {
        // Critério de aceite 8: economia de banda do proxy residencial (§5.3)
        HumanDelay.Scale = 0;
        using var metrics = new ChinaMarketMetrics();
        await using var context = await _browser.NewContextAsync();

        var staticAttempts = 0;
        var staticServed = 0;
        context.Request += (_, req) =>
        {
            if (req.Url.EndsWith(".png", StringComparison.Ordinal) || req.Url.EndsWith(".woff2", StringComparison.Ordinal))
                Interlocked.Increment(ref staticAttempts);
        };

        await RouteAllAsync(context, Fixture("search_fone-tws.xhr.json"),
            r => r.FulfillAsync(new() { ContentType = "text/html", Body = Fixture("product_tws_multi-sku.html") }));
        // Registrada por último = primeira checada no context; a rota da PÁGINA (scraper) tem prioridade
        await context.RouteAsync("**/*.{png,woff2}", r =>
        {
            Interlocked.Increment(ref staticServed);
            return r.FulfillAsync(new() { ContentType = "image/png", Body = "png" });
        });

        var progress = Substitute.For<IScrapeProgress>();
        var scraper = CreateScraper(metrics);

        var items = await scraper.ScrapeAsync(Context(context, progress), CancellationToken.None).ToListAsync();

        items.Should().ContainSingle();
        staticAttempts.Should().BeGreaterThan(0, "as páginas sintéticas referenciam .png/.woff2");
        staticServed.Should().Be(0, "nenhum request estático pode passar do RouteAsync da página");
    }
}

using System.Diagnostics.Metrics;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Resilience;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Trait("Category", "ScrapingCore")]
public sealed class PageVisitTests
{
    /// <summary>Throttle nulo para não depender de Redis nos testes de PageVisit.</summary>
    private sealed class NoopThrottle : IDomainThrottle
    {
        public Task WaitAsync(string domain, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> TryTakeTokenAsync(string domain, BucketRule rule) => Task.FromResult(true);
    }

    private static IPage PageReturning(int status, string html, string finalUrl)
    {
        var resp = Substitute.For<IResponse>();
        resp.Status.Returns(status);
        var page = Substitute.For<IPage>();
        page.GotoAsync(Arg.Any<string>(), Arg.Any<PageGotoOptions>()).Returns(Task.FromResult<IResponse?>(resp));
        page.ContentAsync().Returns(Task.FromResult(html));
        page.Url.Returns(finalUrl);
        return page;
    }

    private static (PageVisit Visit, ChinaMarketMetrics Metrics) CreateVisit()
    {
        var metrics = new ChinaMarketMetrics();
        var visit = new PageVisit(new NoopThrottle(), new BlockDetector(Options.Create(new BlockDetectorOptions())), metrics);
        return (visit, metrics);
    }

    [Fact]
    public async Task Status_429_lanca_BlockedException_HardBlock_e_registra_metrica()
    {
        // Critério de aceite 3 (parte 1): 429 → BlockedException(HardBlock) + PageTimeMs registrado
        HumanDelay.Scale = 0; // zera os delays humanos no fluxo deste teste
        var (visit, metrics) = CreateVisit();
        using var _ = metrics;

        double? recorded = null;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "chinamarket.scrape.page_time")
                    l.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) => recorded = value);
        listener.Start();

        var page = PageReturning(429, new string('a', 3000), "https://pt.aliexpress.com/w");
        var act = () => visit.GotoAsync(page, "https://pt.aliexpress.com/w", null, CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<BlockedException>()).Which;
        ex.Signal.Should().Be(BlockSignal.HardBlock);
        ex.Domain.Should().Be("pt.aliexpress.com");
        ex.HttpStatus.Should().Be(429);
        recorded.Should().NotBeNull("a métrica PageTimeMs deve ser registrada mesmo em bloqueio");
    }

    [Fact]
    public async Task Html_com_baxia_dialog_lanca_BlockedException_Captcha()
    {
        // Critério de aceite 3 (parte 2)
        HumanDelay.Scale = 0;
        var (visit, metrics) = CreateVisit();
        using var _ = metrics;

        var html = "<html><div id='baxia-dialog'>" + new string('a', 3000) + "</div></html>";
        var page = PageReturning(200, html, "https://pt.aliexpress.com/w");
        var act = () => visit.GotoAsync(page, "https://pt.aliexpress.com/w", null, CancellationToken.None);

        (await act.Should().ThrowAsync<BlockedException>()).Which.Signal.Should().Be(BlockSignal.Captcha);
    }

    [Fact]
    public async Task SuspiciousEmpty_nao_lanca_e_devolve_a_resposta()
    {
        HumanDelay.Scale = 0;
        var (visit, metrics) = CreateVisit();
        using var _ = metrics;

        var page = PageReturning(200, "<html>quase vazio</html>", "https://www.rakumart.com.br/s");
        var resp = await visit.GotoAsync(page, "https://www.rakumart.com.br/s", null, CancellationToken.None);

        resp.Should().NotBeNull("SuspiciousEmpty não lança: o scraper decide (parse → ParseException)");
    }
}

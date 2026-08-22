using System.Diagnostics.Metrics;
using ChinaMarket.Core.Observability;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.UnitTests.Observability;

/// <summary>
/// Instrumentos do <see cref="ChinaMarketMetrics"/> (spec 00-07): nomes/descrições-fórmula da
/// arquitetura §5.3 e emissão de medições com tags observável via <see cref="MeterListener"/>.
/// </summary>
[Trait("Category", "Ops")]
public sealed class ChinaMarketMetricsTests
{
    [Fact]
    public void ScrapePages_add_emite_medicao_com_nome_e_tags()
    {
        using var metrics = new ChinaMarketMetrics();
        long total = 0;
        string? instrumentName = null;
        var tags = new Dictionary<string, object?>();

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ChinaMarketMetrics.MeterName && instrument.Name == "chinamarket.scrape.pages")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, measurementTags, _) =>
        {
            instrumentName = instrument.Name;
            Interlocked.Add(ref total, measurement);
            foreach (var tag in measurementTags)
                tags[tag.Key] = tag.Value;
        });
        listener.Start();

        metrics.ScrapePages.Add(1, new("platform", "Rakumart"), new("outcome", "success"));

        total.Should().Be(1);
        instrumentName.Should().Be("chinamarket.scrape.pages");
        tags.Should().Contain("platform", "Rakumart");
        tags.Should().Contain("outcome", "success");
    }

    [Fact]
    public void PageTimeMs_record_emite_histograma_em_ms()
    {
        using var metrics = new ChinaMarketMetrics();
        double recorded = 0;

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == ChinaMarketMetrics.MeterName && instrument.Name == "chinamarket.scrape.page_time")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, _, _) => recorded = measurement);
        listener.Start();

        metrics.PageTimeMs.Record(123.4, new("platform", "Shopee"), new("page_type", "search"));

        recorded.Should().Be(123.4);
        metrics.PageTimeMs.Unit.Should().Be("ms");
    }

    [Fact]
    public void Instrumentos_tem_nomes_da_arquitetura_e_descricoes_com_formula()
    {
        using var metrics = new ChinaMarketMetrics();

        metrics.ScrapePages.Name.Should().Be("chinamarket.scrape.pages");
        metrics.BlocksDetected.Name.Should().Be("chinamarket.scrape.blocks");
        metrics.CaptchasSolved.Name.Should().Be("chinamarket.scrape.captchas");
        metrics.PageTimeMs.Name.Should().Be("chinamarket.scrape.page_time");
        metrics.PurchaseStepDurationMs.Name.Should().Be("chinamarket.purchase.step_duration");
        metrics.PurchaseOutcomes.Name.Should().Be("chinamarket.purchase.outcomes");
        metrics.MatchVerdicts.Name.Should().Be("chinamarket.match.verdicts");
        metrics.LlmTokens.Name.Should().Be("chinamarket.llm.tokens");

        // As taxas da arquitetura são derivadas; a fórmula fica registrada na descrição do contador.
        metrics.ScrapePages.Description.Should().Contain("scrape_success_rate");
        metrics.BlocksDetected.Description.Should().Contain("block_rate_by_proxy");
        metrics.CaptchasSolved.Description.Should().Contain("captcha_rate");
        metrics.PageTimeMs.Description.Should().Be("avg_page_time");
        metrics.PurchaseStepDurationMs.Description.Should().Be("purchase_step_duration");
    }

    [Fact]
    public void ActivitySource_tem_o_nome_chinamarket()
    {
        ChinaMarketActivitySource.Name.Should().Be("ChinaMarket");
        ChinaMarketActivitySource.Instance.Name.Should().Be("ChinaMarket");
    }
}

using System.Diagnostics;
using ChinaMarket.Scraping.Core.AntiBot;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Trait("Category", "ScrapingCore")]
public sealed class HumanDelayTests
{
    [Fact]
    public void Sample_fica_no_intervalo_em_10000_amostras()
    {
        var samples = Enumerable.Range(0, 10_000).Select(_ => HumanDelay.Sample(1500, 6000)).ToArray();

        samples.Min().Should().BeGreaterThanOrEqualTo(1500);
        samples.Max().Should().BeLessThanOrEqualTo(6000);
    }

    [Fact]
    public void Sample_tem_cauda_longa_mediana_menor_que_media()
    {
        var samples = Enumerable.Range(0, 10_000).Select(_ => HumanDelay.Sample(1500, 6000))
            .OrderBy(x => x).ToArray();

        var median = (samples[4999] + samples[5000]) / 2.0;
        var mean = samples.Average();

        median.Should().BeLessThan(mean, "maioria das amostras deve ser curta, com cauda longa");
    }

    [Fact]
    public void Scale_default_e_1()
    {
        HumanDelay.Scale.Should().Be(1.0);
    }

    [Fact]
    public async Task Scale_zero_zera_o_delay()
    {
        HumanDelay.Scale = 0;

        var sw = Stopwatch.StartNew();
        await HumanDelay.RandomAsync(1500, 6000, CancellationToken.None);
        sw.Stop();

        sw.ElapsedMilliseconds.Should().BeLessThan(200, "com Scale=0 o delay deve ser zero");
        HumanDelay.Sample(1500, 6000).Should().Be(0);
    }
}

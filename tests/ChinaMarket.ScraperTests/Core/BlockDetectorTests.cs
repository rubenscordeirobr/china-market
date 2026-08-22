using ChinaMarket.Scraping.Core.AntiBot;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using Xunit;

namespace ChinaMarket.ScraperTests.Core;

[Trait("Category", "ScrapingCore")]
public sealed class BlockDetectorTests
{
    private static BlockDetector Detector => new(Options.Create(new BlockDetectorOptions()));

    /// <summary>Preenche o HTML até passar de MinHtmlLength (para não cair em SuspiciousEmpty).</summary>
    private static string Pad(string html) => html + new string(' ', 4000);

    [Theory]
    [InlineData(403, "<html>ok</html>", "https://x.test/", BlockSignal.HardBlock, true)]
    [InlineData(429, "<html>ok</html>", "https://x.test/", BlockSignal.HardBlock, true)]
    [InlineData(503, "<html>ok</html>", "https://x.test/", BlockSignal.HardBlock, true)]
    [InlineData(200, "<html><div id='baxia-dialog'></div></html>", "https://x.test/", BlockSignal.Captcha, true)]
    [InlineData(200, "<html>punish?x5secdata=abc</html>", "https://x.test/", BlockSignal.Captcha, true)]
    [InlineData(200, "<html>_____tmd_____</html>", "https://x.test/", BlockSignal.Captcha, true)]
    [InlineData(200, "<html>id=nc_1_n1z</html>", "https://x.test/", BlockSignal.Captcha, true)]
    [InlineData(200, "<html>ok</html>", "https://x.test/passport/login", BlockSignal.LoginRedirect, true)]
    [InlineData(200, "<html>ok</html>", "https://x.test/account/signin?r=1", BlockSignal.LoginRedirect, true)]
    [InlineData(200, "<html>curto</html>", "https://x.test/", BlockSignal.SuspiciousEmpty, false)]
    [InlineData(200, "<html>página normal de produto</html>", "https://x.test/produto/1", BlockSignal.None, true)]
    public void Inspect_classifica(int status, string html, string url, BlockSignal expected, bool pad)
    {
        var resp = Substitute.For<IResponse>();
        resp.Status.Returns(status);

        Detector.Inspect(resp, pad ? Pad(html) : html, url).Should().Be(expected);
    }

    [Fact]
    public void Inspect_resposta_nula_com_html_normal_retorna_None()
    {
        Detector.Inspect(null, Pad("<html>ok</html>"), "https://x.test/").Should().Be(BlockSignal.None);
    }

    [Fact]
    public void SuspiciousEmpty_nao_lanca_excecao()
    {
        // Critério de aceite 4: HTML de 900 bytes e status 200 → SuspiciousEmpty, nenhuma exceção
        var resp = Substitute.For<IResponse>();
        resp.Status.Returns(200);
        var html = new string('a', 900);

        var act = () => Detector.Inspect(resp, html, "https://x.test/");
        act.Should().NotThrow().Which.Should().Be(BlockSignal.SuspiciousEmpty);
    }
}

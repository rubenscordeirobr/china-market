using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;

namespace ChinaMarket.ScraperTests.AliExpress;

/// <summary>
/// Critério de aceite 1: o cookie <c>aep_usuc_f</c> fixado por <see cref="AliExpressLocale"/> é
/// enviado nas navegações. Chromium real + rota local que ecoa o header <c>Cookie</c> — sem internet.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AliExpressLocaleTests : IAsyncLifetime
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

    [Fact]
    public async Task EnsureAsync_faz_o_navegador_enviar_aep_usuc_f_com_BRL_e_regiao_BR()
    {
        await using var context = await _browser.NewContextAsync();
        await context.RouteAsync("**/*", r =>
        {
            r.Request.Headers.TryGetValue("cookie", out var cookie);
            return r.FulfillAsync(new() { ContentType = "text/plain", Body = cookie ?? "(sem cookie)" });
        });

        await AliExpressLocale.EnsureAsync(context, CancellationToken.None);

        var page = await context.NewPageAsync();
        await page.GotoAsync("https://pt.aliexpress.com/w/wholesale-fone-tws.html");
        var echoed = await page.ContentAsync();

        echoed.Should().Contain("aep_usuc_f=", "o cookie de locale precisa viajar em toda navegação")
            .And.Contain("c_tp=BRL").And.Contain("region=BR").And.Contain("intl_locale=pt_BR");
    }

    [Fact]
    public async Task EnsureAsync_e_idempotente_nao_duplica_o_cookie()
    {
        await using var context = await _browser.NewContextAsync();

        await AliExpressLocale.EnsureAsync(context, CancellationToken.None);
        await AliExpressLocale.EnsureAsync(context, CancellationToken.None);

        var cookies = await context.CookiesAsync(["https://pt.aliexpress.com"]);
        cookies.Where(c => c.Name == "aep_usuc_f").Should().ContainSingle()
            .Which.Value.Should().Contain("site=bra").And.Contain("b_locale=pt_BR");
    }

    [Fact]
    public void Cookies_fixam_site_moeda_regiao_e_expiram_em_30_dias()
    {
        var now = DateTimeOffset.UtcNow;
        var cookies = AliExpressLocale.Cookies(now);

        var aep = cookies.Single(c => c.Name == "aep_usuc_f");
        aep.Value.Should().Contain("site=bra").And.Contain("c_tp=BRL").And.Contain("region=BR").And.Contain("b_locale=pt_BR");
        aep.Domain.Should().Be(".aliexpress.com");
        aep.Expires.Should().BeApproximately(now.AddDays(30).ToUnixTimeSeconds(), 5f);
        cookies.Select(c => c.Name).Should().Contain(["intl_locale", "xman_us_f"]);
    }
}

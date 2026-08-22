using FluentAssertions;
using Microsoft.Playwright;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Critério de aceite 4 do spec 01-07: o replay de HAR serve as URLs gravadas e ABORTA qualquer
/// request fora do HAR (nunca vai à internet); o <see cref="RoutedPageFixture"/> é fail-closed.
/// </summary>
[Collection(BrowserCollection.Name)]
[Trait("Category", "Browser")]
public sealed class HarReplayTests(HarReplayFixture har)
{
    [Fact]
    public async Task Har_replay_serve_pagina_e_xhr_gravadas_sem_internet()
    {
        var page = await har.PageFromHarAsync("rakumart", "search_fone-tws", CancellationToken.None);
        try
        {
            await page.GotoAsync("https://www.rakumart.com.br/search?keyword=fone-tws&page=1",
                new() { WaitUntil = WaitUntilState.DOMContentLoaded });

            (await page.Locator(".goods-item").CountAsync()).Should().Be(5, "o HAR gravou 5 cards");

            // XHR presente no HAR responde local
            var json = await page.EvaluateAsync<string>(
                "() => fetch('/api/goods/search?keyword=fone-tws').then(r => r.text())");
            json.Should().Contain("\"goods_id\":\"H2001\"");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    [Fact]
    public async Task Url_fora_do_HAR_e_abortada_nunca_vai_a_internet()
    {
        var page = await har.PageFromHarAsync("rakumart", "search_fone-tws", CancellationToken.None);
        try
        {
            await page.GotoAsync("https://www.rakumart.com.br/search?keyword=fone-tws&page=1",
                new() { WaitUntil = WaitUntilState.DOMContentLoaded });

            // HarNotFound.Abort: fetch de URL ausente do HAR rejeita (TypeError: Failed to fetch)
            var outcome = await page.EvaluateAsync<string>(
                "() => fetch('/api/nao-gravada').then(() => 'ok').catch(() => 'aborted')");
            outcome.Should().Be("aborted", "request fora do HAR deve ser abortada, não ir à rede");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }

    [Fact]
    public async Task RoutedPageFixture_e_fail_closed_rota_nao_mapeada_responde_404_local()
    {
        var page = await new RoutedPageFixture(har).NewPageAsync(new Dictionary<string, RouteReply>
        {
            ["**/search**"] = new(200, FixtureLoader.Html("rakumart", "search_carregador-usb_p1")),
        }, CancellationToken.None);
        try
        {
            var ok = await page.GotoAsync("https://www.rakumart.com.br/search?keyword=carregador+usb");
            ok!.Status.Should().Be(200);
            (await page.Locator(".goods-item").CountAsync()).Should().Be(20);

            var other = await page.GotoAsync("https://exemplo-fora-do-teste.com.br/qualquer");
            other!.Status.Should().Be(404, "catch-all local responde 404 — nada escapa para a internet");
            (await other.TextAsync()).Should().Contain("not routed in test");
        }
        finally
        {
            await page.Context.CloseAsync();
        }
    }
}

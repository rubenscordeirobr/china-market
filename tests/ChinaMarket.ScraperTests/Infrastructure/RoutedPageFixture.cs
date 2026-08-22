using ChinaMarket.Scraping.Core.Browser;
using Microsoft.Playwright;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>Resposta programada de uma rota do <see cref="RoutedPageFixture"/>.</summary>
/// <param name="Status">Status HTTP.</param>
/// <param name="Body">Corpo da resposta.</param>
/// <param name="ContentType">Content-Type (default HTML).</param>
public sealed record RouteReply(int Status, string Body, string ContentType = "text/html; charset=utf-8");

/// <summary>
/// Rotas programáveis por glob → (status, body, contentType), para cenários de bloqueio/captcha/
/// ships-from. Fail-closed: o catch-all responde 404 local — nenhuma request escapa para a internet.
/// </summary>
/// <param name="browsers">Fixture com o pool de browsers compartilhado.</param>
public sealed class RoutedPageFixture(HarReplayFixture browsers)
{
    /// <summary>Cria um context pt-BR com as rotas dadas + catch-all 404 e devolve uma página nova.</summary>
    public async Task<IPage> NewPageAsync(IDictionary<string, RouteReply> routes, CancellationToken ct)
    {
        var ctx = await browsers.Browsers.NewContextAsync(
            BrowserLaunchProfile.Headless, new() { Locale = "pt-BR" }, ct);

        // Playwright testa rotas da última registrada para a primeira: o catch-all entra ANTES.
        await ctx.RouteAsync("**/*", r => r.FulfillAsync(new()
        {
            Status = 404,
            ContentType = "text/plain",
            Body = "not routed in test",
        }));
        foreach (var (glob, reply) in routes)
        {
            await ctx.RouteAsync(glob, r => r.FulfillAsync(new()
            {
                Status = reply.Status,
                Body = reply.Body,
                ContentType = reply.ContentType,
            }));
        }

        return await ctx.NewPageAsync();
    }
}

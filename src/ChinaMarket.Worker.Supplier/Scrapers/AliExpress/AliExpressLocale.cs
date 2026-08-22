using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>
/// Fixa país de envio, moeda BRL e idioma pt-BR via cookies <b>antes da primeira navegação</b>
/// (§5.2: sem isso o preço vem em USD/CNY conforme o IP do proxy). O valor do <c>aep_usuc_f</c> é
/// HIPÓTESE baseada no formato conhecido — validar no dia 1 lendo o cookie que o próprio site grava
/// ao escolher "Brasil / BRL / Português" no rodapé (ver docs/sites/aliexpress.md). A verificação de
/// runtime é <c>AliExpressParser.DetectCurrency == BRL</c>; divergência lança
/// <c>LocaleMismatchException</c> (o run falha cedo, sem poluir preços).
/// </summary>
public static class AliExpressLocale
{
    private const string Domain = ".aliexpress.com";

    /// <summary>Cookies que fixam país de envio, moeda, idioma e região de preço.</summary>
    public static Cookie[] Cookies(DateTimeOffset now) =>
    [
        new()
        {
            Name = "aep_usuc_f",
            Value = "site=bra&c_tp=BRL&region=BR&b_locale=pt_BR&ups_d=1|1|1|1&ups_u_t=" + now.ToUnixTimeMilliseconds(),
            Domain = Domain,
            Path = "/",
            Expires = now.AddDays(30).ToUnixTimeSeconds(),
            Secure = true,
            SameSite = SameSiteAttribute.None,
        },
        new()
        {
            Name = "intl_locale",
            Value = "pt_BR",
            Domain = Domain,
            Path = "/",
            Expires = now.AddDays(30).ToUnixTimeSeconds(),
        },
        new()
        {
            Name = "xman_us_f",
            Value = "x_locale=pt_BR&x_l=0&x_c_chg=1&acs_rt=",
            Domain = Domain,
            Path = "/",
            Expires = now.AddDays(30).ToUnixTimeSeconds(),
        },
    ];

    /// <summary>Garante os cookies no context (idempotente — não duplica quando já fixados).</summary>
    public static async Task EnsureAsync(IBrowserContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await ctx.CookiesAsync(["https://pt.aliexpress.com"]);
        if (existing.Any(c => c.Name == "aep_usuc_f"
                && c.Value.Contains("c_tp=BRL", StringComparison.Ordinal)
                && c.Value.Contains("region=BR", StringComparison.Ordinal)))
            return;
        await ctx.AddCookiesAsync(Cookies(DateTimeOffset.UtcNow));
    }
}

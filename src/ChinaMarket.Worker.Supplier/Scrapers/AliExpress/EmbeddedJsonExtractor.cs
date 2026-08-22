using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>
/// Extrai o JSON embutido da página (objeto global tipo <c>runParams</c>/<c>_dida_config_</c>).
/// Os caminhos tentados vêm de <c>embedded.globals</c> do <c>aliexpress.selectors.json</c> — quando
/// o site renomeia o objeto, o conserto é editar o JSON de seletores, não este código.
/// </summary>
public static partial class EmbeddedJsonExtractor
{
    private const string PathReader = """
        (path) => {
            try {
                const v = path.split('.').reduce((o, k) => o == null ? undefined : o[k], window);
                return v == null ? null : JSON.stringify(v);
            } catch { return null; }
        }
        """;

    /// <summary>Payloads menores que isso são descartados (objeto global existe mas está vazio).</summary>
    private const int MinJsonLength = 200;

    /// <summary>
    /// Tenta cada caminho global em ordem (ex.: <c>runParams.data</c>); devolve o primeiro JSON não
    /// nulo e o caminho usado. Fallback: regex no HTML SSR (<see cref="TryFromHtml"/>).
    /// </summary>
    public static async Task<(string Json, string Path)?> TryAsync(IPage page, IReadOnlyList<string> globals)
    {
        foreach (var path in globals)
        {
            var json = await page.EvaluateAsync<string?>(PathReader, path);
            if (json is { Length: > MinJsonLength })
                return (json, path);
        }

        return TryFromHtml(await page.ContentAsync());
    }

    /// <summary>
    /// Fallback SSR: localiza <c>window.{objeto} = {…};</c> num <c>&lt;script&gt;</c> inline. A regex
    /// serve só para achar o bloco — o parse é do System.Text.Json (no <c>AliExpressParser</c>).
    /// </summary>
    public static (string Json, string Path)? TryFromHtml(string html)
    {
        var m = SsrGlobalRegex().Match(html);
        return m.Success ? (m.Groups[2].Value, m.Groups[1].Value) : null;
    }

    [GeneratedRegex(
        @"window\.(runParams|_d_c_|__AER_DATA__|_dida_config_)\s*=\s*(\{.*?\});?\s*</script>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex SsrGlobalRegex();
}

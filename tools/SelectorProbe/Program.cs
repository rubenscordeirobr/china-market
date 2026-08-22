// SelectorProbe — valida hipóteses de seletor no site real (spec 01-01, tarefa 4).
// Uso: DOTNET_ENVIRONMENT=Development dotnet run --project tools/SelectorProbe -- <site> <page> "<keyword>"
// Ex.:  dotnet run --project tools/SelectorProbe -- rakumart search "fone tws"
// Abre a página com browser headed, imprime `count` de cada seletor e retorna exit code 1
// se algum seletor `required` tiver count == 0. O resultado é colado no PR que ajusta o JSON
// e incrementa `version`.
using System.Globalization;
using ChinaMarket.Scraping.Core.Selectors;
using Microsoft.Playwright;

if (args.Length < 3)
{
    Console.Error.WriteLine("Uso: SelectorProbe <site> <page> <keyword>   ex.: SelectorProbe rakumart search \"fone tws\"");
    return 2;
}

var (site, pageKey, keyword) = (args[0], args[1], args[2]);
var registry = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors"));
var set = registry.Get(site);
if (!set.Pages.TryGetValue(pageKey, out var pageDef))
{
    Console.Error.WriteLine($"Página '{pageKey}' não existe em {site}.selectors.json (v{set.Version})");
    return 2;
}

var url = set.BaseUrl + pageDef.Url
    .Replace("{keyword}", Uri.EscapeDataString(keyword), StringComparison.Ordinal)
    .Replace("{page}", "1", StringComparison.Ordinal);

Console.WriteLine($"SelectorProbe {site}.{pageKey} v{set.Version}");
Console.WriteLine($"URL: {url}");

using var pw = await Playwright.CreateAsync();
await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = false });
await using var context = await browser.NewContextAsync(new() { Locale = "pt-BR", TimezoneId = "America/Sao_Paulo" });
var page = await context.NewPageAsync();
await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
await page.WaitForTimeoutAsync(3_000); // dá tempo para conteúdo dinâmico

var failures = 0;
foreach (var (key, def) in pageDef.Selectors)
{
    int count;
    try
    {
        count = await page.Locate(def).CountAsync();
    }
    catch (PlaywrightException ex)
    {
        Console.WriteLine($"  {key,-20} ERRO: {ex.Message}");
        failures++;
        continue;
    }

    var line = string.Create(CultureInfo.InvariantCulture,
        $"  {key,-20} required={def.Required} count={count}{(def.Note is null ? string.Empty : $"  [{def.Note}]")}");
    Console.WriteLine(line);
    if (def.Required && count == 0)
        failures++;
}

Console.WriteLine(failures == 0
    ? "OK: todos os seletores required encontraram elementos."
    : $"FALHA: {failures} seletor(es) required com count=0 — ajustar o JSON e incrementar version.");
return failures == 0 ? 0 : 1;

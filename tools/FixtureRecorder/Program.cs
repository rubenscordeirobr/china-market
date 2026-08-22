// FixtureRecorder — grava fixtures HTML/JSON/HAR anonimizadas + trace (spec 01-07, tarefa 2).
// Roda FORA do CI, na máquina do dev, com fingerprint pt-BR coerente (01-02). NÃO usa SessionManager
// (exigiria Postgres/proxies); para gravar logado, exporte o storageState e passe --storage-state.
//
// Uso:
//   dotnet run --project tools/FixtureRecorder -- --site aliexpress --name product_tws \
//     --url "https://pt.aliexpress.com/item/1005006.html" \
//     --har --html --json-global "runParams.data,_d_c_.DCData" --trace --strip
//
// Saída: tests/ChinaMarket.ScraperTests/Fixtures/{site}/... + fixtures.manifest.json atualizado;
// trace em test-results/traces/{site}-{name}.zip (gitignored) — abre com `npx playwright show-trace`.
using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.AntiBot;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Selectors;
using ChinaMarket.Scraping.Core.State;
using FixtureRecorder;
using Microsoft.Playwright;

string? site = null, url = null, name = null, jsonGlobals = null, storageState = null;
bool har = false, html = false, trace = false, strip = false, headless = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--site": site = args[++i]; break;
        case "--url": url = args[++i]; break;
        case "--name": name = args[++i]; break;
        case "--json-global": jsonGlobals = args[++i]; break;
        case "--storage-state": storageState = args[++i]; break;
        case "--har": har = true; break;
        case "--html": html = true; break;
        case "--trace": trace = true; break;
        case "--strip": strip = true; break;
        case "--headless": headless = true; break;
        default:
            Console.Error.WriteLine($"Argumento desconhecido: {args[i]}");
            return 2;
    }
}

if (site is null || url is null || name is null || (!har && !html && jsonGlobals is null))
{
    Console.Error.WriteLine("Uso: FixtureRecorder --site <site> --url <url> --name <nome> [--har] [--html] " +
        "[--json-global \"a.b,c.d\"] [--trace] [--strip] [--storage-state <arquivo.json>] [--headless]");
    return 2;
}

// Raiz do repositório (ChinaMarket.slnx) a partir do diretório corrente
var repoRoot = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(repoRoot, "ChinaMarket.slnx")))
{
    repoRoot = Path.GetDirectoryName(repoRoot)
        ?? throw new DirectoryNotFoundException("Rode a partir do repositório (ChinaMarket.slnx não encontrado)");
}

var fixturesRoot = Path.Combine(repoRoot, "tests", "ChinaMarket.ScraperTests", "Fixtures");
var siteDir = Path.Combine(fixturesRoot, site);
Directory.CreateDirectory(siteDir);

var selectorsVersion = new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")).Get(site).Version;
var platform = site.ToLowerInvariant() switch
{
    "rakumart" => PlatformCode.Rakumart,
    "aliexpress" => PlatformCode.AliExpress,
    "mercadolivre" => PlatformCode.MercadoLivre,
    "shopee" => PlatformCode.Shopee,
    _ => PlatformCode.Rakumart,
};
var fp = new JsonFingerprintStore(Path.Combine(AppContext.BaseDirectory, "Fingerprints", "profiles.pt-BR.json"))
    .Pick(platform, accountId: null);
Console.WriteLine($"FixtureRecorder {site}/{name} (selectors v{selectorsVersion}, fingerprint {fp.Id})");

var globals = (jsonGlobals ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

using var pw = await Playwright.CreateAsync();
await using var browser = await pw.Chromium.LaunchAsync(new()
{
    Headless = headless,
    Args = ["--disable-blink-features=AutomationControlled", "--no-first-run", "--lang=pt-BR"],
});

var harRelKey = $"{site}/har/{name}.har";
var harPath = Path.Combine(fixturesRoot, site, "har", $"{name}.har");
if (har)
    Directory.CreateDirectory(Path.GetDirectoryName(harPath)!);

var ctxOptions = new BrowserNewContextOptions
{
    UserAgent = fp.UserAgent,
    ViewportSize = new ViewportSize { Width = fp.Width, Height = fp.Height },
    DeviceScaleFactor = fp.DeviceScaleFactor,
    Locale = fp.Locale,
    TimezoneId = fp.TimezoneId,
    Geolocation = new Geolocation { Latitude = (float)fp.Latitude, Longitude = (float)fp.Longitude },
    Permissions = ["geolocation"],
    ExtraHTTPHeaders = new Dictionary<string, string> { ["Accept-Language"] = "pt-BR,pt;q=0.9,en;q=0.8" },
    StorageStatePath = storageState,
    RecordHarPath = har ? harPath : null,
    RecordHarContent = har ? HarContentPolicy.Embed : null,   // texto embutido; binários omitidos no pós-processo
    RecordHarMode = har ? HarMode.Minimal : null,
};

var context = await browser.NewContextAsync(ctxOptions);
await context.AddInitScriptAsync(StealthScripts.Render(fp));
if (trace)
    await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = false });

var page = await context.NewPageAsync();
await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 90_000 });
await HumanDelay.RandomAsync(1_500, 4_000, CancellationToken.None);
await HumanBehavior.ScrollLikeHumanAsync(page);

if (html)
{
    var content = await page.ContentAsync();
    if (strip)
        content = HtmlStripper.Strip(content, globals.Select(g => g.Split('.')[0]).ToArray());
    content = Anonymizer.Text(content);
    var rel = $"{site}/{name}.html";
    File.WriteAllText(Path.Combine(fixturesRoot, site, $"{name}.html"), content);
    Manifest.Upsert(fixturesRoot, rel, url, selectorsVersion, "gravada pelo FixtureRecorder --html" + (strip ? " --strip" : string.Empty));
    Console.WriteLine($"  html    → Fixtures/{rel} ({content.Length / 1024} KB)");
}

foreach (var global in globals)
{
    var json = await page.EvaluateAsync<string?>(
        "p => { const v = p.split('.').reduce((o, k) => (o == null ? o : o[k]), window); return v ? JSON.stringify(v) : null; }",
        global);
    if (json is null)
    {
        Console.WriteLine($"  global  {global}: ausente na página");
        continue;
    }

    var rel = $"{site}/{name}.embedded.json";
    File.WriteAllText(Path.Combine(fixturesRoot, site, $"{name}.embedded.json"), Anonymizer.Json(json));
    Manifest.Upsert(fixturesRoot, rel, url, selectorsVersion, $"window.{global} (FixtureRecorder --json-global)");
    Console.WriteLine($"  json    → Fixtures/{rel} (window.{global})");
    break;   // primeiro global encontrado vence (ordem = prioridade)
}

if (trace)
{
    var tracePath = Path.Combine(repoRoot, "test-results", "traces", $"{site}-{name}.zip");
    Directory.CreateDirectory(Path.GetDirectoryName(tracePath)!);
    await context.Tracing.StopAsync(new() { Path = tracePath });   // NÃO commitado (.gitignore **/traces/*.zip)
    Console.WriteLine($"  trace   → {Path.GetRelativePath(repoRoot, tracePath)} (npx playwright show-trace)");
}

await context.CloseAsync();   // fecha → HAR é gravado

if (har)
{
    HarPostProcessor.OmitBinariesAndSecrets(harPath);
    Manifest.Upsert(fixturesRoot, harRelKey, url, selectorsVersion, "gravada pelo FixtureRecorder --har (pós-processado)");
    Console.WriteLine($"  har     → Fixtures/{harRelKey}");
}

Console.WriteLine("OK — revise o diff das fixtures (anonimização/LGPD) antes de commitar.");
return 0;

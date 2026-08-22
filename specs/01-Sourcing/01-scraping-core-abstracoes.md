# 01-01 — ChinaMarket.Scraping.Core: abstrações Playwright, throttle, detecção de bloqueio e resiliência

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | playwright-scraper |
| Depende de | 00-01 (solução/CPM: Microsoft.Playwright 1.49, Polly 8, StackExchange.Redis), 00-02 (imagem Playwright + Redis), 00-03 (enums `PlatformCode`), 00-06 (`AddChinaMarketRedis`/`IConnectionMultiplexer`), 00-07 (`ChinaMarketMetrics`, `ChinaMarketActivitySource`) |
| Estimativa | 3d |
| Status | done |

## Objetivo

Entregar em `src/ChinaMarket.Scraping.Core` a base que **todos** os scrapers (Rakumart, AliExpress, e na fase 02 Mercado Livre/Shopee) vão usar: a interface `IScraper<TResult>` e o `ScrapeContext`; o `PlaywrightBrowserPool` (implementa `IBrowserProvider`, singleton, 1 browser por processo worker, N contexts); o `SelectorRegistry` que carrega `Selectors/{site}.selectors.json` versionado (nenhum seletor em C#); `HumanDelay`; `DomainThrottle` (token bucket no Redis com script Lua atômico); `BlockDetector` + `BlockedException`; e a política Polly de retry + circuit breaker **por domínio**. O spec 01-02 (sessões/proxies) se encaixa nessas abstrações; 01-03/01-04 são os primeiros consumidores reais.

## Contexto (trechos da arquitetura relevantes)

- §1.2: `ChinaMarket.Scraping.Core/ # Abstrações Playwright, SessionManager, AntiBot, Parsers, BlockDetector`; referenciado pelos 3 workers.
- §5.1 Camada 3 — Comportamento: "Rate limit por domínio: token bucket no Redis"; "Jitter humano: delays 1,5–6 s, scroll, mouse move, digitação com ritmo"; "Navegação orgânica: home → busca → produto".
- §5.1 Camada 4 — D4: "Detecção de bloqueio: 403 · 429 · captcha · redirect login · DOM vazio". Camada 5 — E3: "Circuit breaker por domínio: pausa 30–120 min após N bloqueios".
- §5.3: código de referência de `DomainThrottle.WaitAsync` e `BlockDetector.Inspect(IResponse?, string html)` → `BlockSignal`; "Circuit breaker (Polly) por domínio: 5 bloqueios em 10 min → pausa 30 min → dobra a cada reincidência"; "Todos os seletores ficam em arquivos `selectors.{site}.json` versionados".
- §4.4 AliExpress: "Usar seletores por `data-*`/texto e `getByRole`, nunca XPath absoluto."
- §7: "Playwright Tracing ligado em falhas"; §9: "Seletores externos versionados, smoke test diário, interceptação de XHR/JSON em vez de DOM".
- Agente `playwright-scraper`: "Cada site tem `I{Site}Scraper` em `Scrapers/` e `Selectors/{site}.selectors.json` — nenhum seletor hard-coded em C#"; "Antes de cada navegação: `throttle.WaitAsync(domain, ct)` + `HumanDelay.Random(1500, 6000)`"; "Depois de cada resposta: `BlockDetector.Inspect`; em `HardBlock`/`Captcha` … lance `BlockedException`".

## Escopo — dentro / fora

**Dentro**
- Pastas `Abstractions/`, `Browser/`, `Selectors/`, `AntiBot/`, `Resilience/`, `DependencyInjection.cs` em `src/ChinaMarket.Scraping.Core`.
- `IScraper<TResult>`, `ScrapeContext`, `ScrapeOutcome`, `PageVisit` (helper que encapsula throttle → goto → inspect).
- `IBrowserProvider`/`PlaywrightBrowserPool`, `BrowserLaunchProfile` (`Headless`, `HeadlessNew`, `Headed`).
- `SelectorRegistry` + schema do JSON + validação no startup + `SelectorSet` tipado.
- `HumanDelay`, `HumanBehavior` (scroll/mouse), `DomainThrottle` (Lua), `ThrottleOptions`.
- `BlockDetector`, `BlockSignal`, `BlockedException`, `ParseException`.
- `ScrapeResiliencePipelines` (Polly v8 `ResiliencePipeline` por domínio) + `DomainCircuitState` persistido no Redis (para sobreviver a restart e ser visível na tela de Operações).
- Testes unitários offline (sem browser) e um teste de `SelectorRegistry` contra os JSONs reais.

**Fora**
- Sessões, proxies, fingerprints, storageState (01-02). Scrapers concretos (01-03, 01-04). Consumer e `scrape_run` (01-05). Solver de CAPTCHA (01-04 define `ICaptchaSolver`; implementação completa na fase 06). Object Storage para screenshots (fase 05).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Estrutura do projeto

```
src/ChinaMarket.Scraping.Core/
├── Abstractions/   IScraper.cs, ScrapeContext.cs, ScrapeOutcome.cs, PageVisit.cs
├── Browser/        IBrowserProvider.cs, PlaywrightBrowserPool.cs, BrowserLaunchProfile.cs, BrowserOptions.cs
├── Selectors/      SelectorRegistry.cs, SelectorSet.cs, SelectorSchema.json, rakumart.selectors.json, aliexpress.selectors.json
├── AntiBot/        HumanDelay.cs, HumanBehavior.cs, DomainThrottle.cs, ThrottleOptions.cs, BlockDetector.cs, BlockSignal.cs
├── Resilience/     ScrapeResiliencePipelines.cs, DomainCircuitState.cs, BlockedException.cs, ParseException.cs
└── DependencyInjection.cs   (AddChinaMarketScraping)
```
`.csproj`: `<ItemGroup><None Include="Selectors\*.json" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>` — os JSONs viajam com o binário e a imagem Docker.

### 2. Abstrações — `Abstractions/`

```csharp
namespace ChinaMarket.Scraping.Core.Abstractions;

/// <summary>Um scraper recebe um contexto (browser context pronto + keywords) e devolve itens tipados via stream.</summary>
public interface IScraper<TResult>
{
    PlatformCode Platform { get; }
    IAsyncEnumerable<TResult> ScrapeAsync(ScrapeContext ctx, CancellationToken ct);
}

/// <summary>Tudo que um scraper precisa para uma execução. Criado pelo worker (01-05) a partir do ScrapeRequested + BotSession (01-02).</summary>
public sealed record ScrapeContext(
    long ScrapeRunId,
    Guid CorrelationId,
    IBrowserContext Browser,                 // já com proxy, fingerprint e storageState (01-02)
    IReadOnlyList<string> Keywords,
    int? CategoryId,
    ScrapeLimits Limits,
    IScrapeProgress Progress)                // callback para contadores do scrape_run
{
    public ILogger Logger { get; init; } = NullLogger.Instance;
}

public sealed record ScrapeLimits(int MaxPagesPerKeyword = 5, int MaxItemsPerRun = 500, TimeSpan MaxDuration = default)
{
    public TimeSpan EffectiveMaxDuration => MaxDuration == default ? TimeSpan.FromMinutes(45) : MaxDuration;
}

public interface IScrapeProgress
{
    ValueTask ItemFoundAsync(CancellationToken ct);
    ValueTask ItemFailedAsync(string reason, CancellationToken ct);
    ValueTask BlockDetectedAsync(BlockSignal signal, string url, CancellationToken ct);
}
```

`Abstractions/PageVisit.cs` — o **único** caminho permitido para navegar (garante throttle + delay + inspeção):

```csharp
public sealed class PageVisit(DomainThrottle throttle, BlockDetector detector, ChinaMarketMetrics metrics)
{
    public async Task<IResponse?> GotoAsync(IPage page, string url, PageVisitOptions? o, CancellationToken ct)
    {
        var domain = new Uri(url).Host;
        await throttle.WaitAsync(domain, ct);
        await HumanDelay.RandomAsync(o?.MinDelayMs ?? 1500, o?.MaxDelayMs ?? 6000, ct);

        var sw = Stopwatch.StartNew();
        var resp = await page.GotoAsync(url, new() { WaitUntil = o?.WaitUntil ?? WaitUntilState.DOMContentLoaded, Timeout = 45_000 });
        var html = await page.ContentAsync();
        metrics.PageTimeMs.Record(sw.Elapsed.TotalMilliseconds, new("platform", o?.Platform ?? "?"), new("page_type", o?.PageType ?? "?"));

        var signal = detector.Inspect(resp, html, page.Url);
        if (signal is BlockSignal.HardBlock or BlockSignal.Captcha or BlockSignal.LoginRedirect)
            throw new BlockedException(domain, signal, url, resp?.Status);
        return resp;
    }
}
public sealed record PageVisitOptions(string? Platform = null, string? PageType = null, int? MinDelayMs = null, int? MaxDelayMs = null, WaitUntilState? WaitUntil = null);
```
`SuspiciousEmpty` **não** lança: o scraper decide (normalmente tenta o parse; se falhar, `ParseException` → conta em `items_failed` e reporta `BlockDetectedAsync`).

### 3. Browser pool — `Browser/`

```csharp
public enum BrowserLaunchProfile { Headless, HeadlessNew, Headed }

public interface IBrowserProvider : IAsyncDisposable
{
    /// <summary>Browser compartilhado do processo (lazy). Uma instância por worker; contexts por sessão.</summary>
    Task<IBrowser> GetBrowserAsync(BrowserLaunchProfile profile, CancellationToken ct);
    /// <summary>Cria um context isolado. O chamador é dono e deve DisposeAsync.</summary>
    Task<IBrowserContext> NewContextAsync(BrowserLaunchProfile profile, BrowserNewContextOptions options, CancellationToken ct);
    int OpenContexts { get; }
}

public sealed class BrowserOptions
{
    public const string Section = "Browser";
    public BrowserLaunchProfile DefaultProfile { get; init; } = BrowserLaunchProfile.HeadlessNew;
    public int MaxContexts { get; init; } = 4;                 // N contexts por browser
    public string? ExecutablePath { get; init; }               // normalmente null (usa PLAYWRIGHT_BROWSERS_PATH)
    public bool TracingOnFailure { get; init; } = true;
    public string TraceDir { get; init; } = "/tmp/chinamarket/traces";
}

public sealed class PlaywrightBrowserPool(IOptions<BrowserOptions> opt, ILogger<PlaywrightBrowserPool> log) : IBrowserProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _contexts = new(opt.Value.MaxContexts, opt.Value.MaxContexts);
    private IPlaywright? _pw;
    private readonly Dictionary<BrowserLaunchProfile, IBrowser> _browsers = new();
    private int _open;
    public int OpenContexts => _open;

    public async Task<IBrowser> GetBrowserAsync(BrowserLaunchProfile profile, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_browsers.TryGetValue(profile, out var b) && b.IsConnected) return b;
            _pw ??= await Playwright.CreateAsync();
            var args = new List<string> { "--disable-blink-features=AutomationControlled", "--no-first-run", "--lang=pt-BR" };
            if (profile == BrowserLaunchProfile.HeadlessNew) args.Add("--headless=new");
            var browser = await _pw.Chromium.LaunchAsync(new()
            {
                Headless = profile != BrowserLaunchProfile.Headed && profile != BrowserLaunchProfile.HeadlessNew, // HeadlessNew usa o arg
                Args = args,
                ExecutablePath = opt.Value.ExecutablePath,
            });
            browser.Disconnected += (_, _) => log.LogWarning("Browser {Profile} desconectou; será relançado no próximo uso", profile);
            _browsers[profile] = browser;
            return browser;
        }
        finally { _gate.Release(); }
    }

    public async Task<IBrowserContext> NewContextAsync(BrowserLaunchProfile profile, BrowserNewContextOptions options, CancellationToken ct)
    {
        await _contexts.WaitAsync(ct);                       // limita N contexts simultâneos
        var browser = await GetBrowserAsync(profile, ct);
        var ctx = await browser.NewContextAsync(options);
        Interlocked.Increment(ref _open);
        ctx.Close += (_, _) => { Interlocked.Decrement(ref _open); _contexts.Release(); };
        return ctx;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var b in _browsers.Values) await b.CloseAsync();
        _pw?.Dispose();
    }
}
```
Regras: `Headed` só em dev (`DOTNET_ENVIRONMENT=Development`) — em produção o pool rejeita com `InvalidOperationException`. O **tracing** (`ctx.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true })`) é iniciado por `PageVisit`-consumidores via extensão `ctx.WithTracingOnFailureAsync(Func<Task>)` que salva `trace.zip` em `TraceDir/{runId}/{timestamp}.zip` apenas quando a ação lança.

### 4. `SelectorRegistry` — seletores externos versionados

Formato de `Selectors/{site}.selectors.json` (exemplo mínimo; os completos ficam em 01-03/01-04):

```json
{
  "$schema": "./SelectorSchema.json",
  "site": "rakumart",
  "version": "2026-08-20.1",
  "baseUrl": "https://www.rakumart.com.br",
  "pages": {
    "search": {
      "url": "/search?keyword={keyword}&page={page}",
      "selectors": {
        "resultCard":   { "css": "[data-testid='product-card'], .goods-item", "required": true, "note": "HIPÓTESE — validar dia 1" },
        "cardLink":     { "css": "a[href*='/product/']", "attr": "href", "required": true },
        "nextPage":     { "role": "link", "name": "Próxima", "required": false }
      },
      "intercept": { "urlGlob": "**/api/**/search**", "required": false }
    }
  }
}
```

```csharp
public sealed record SelectorDef(string? Css, string? Role, string? Name, string? Text, string? Attr, bool Required = true, string? Note = null);
public sealed record InterceptDef(string UrlGlob, bool Required = false, string? JsonPath = null);
public sealed record PageDef(string Url, IReadOnlyDictionary<string, SelectorDef> Selectors, InterceptDef? Intercept);
public sealed record SelectorSet(string Site, string Version, string BaseUrl, IReadOnlyDictionary<string, PageDef> Pages)
{
    public SelectorDef Get(string page, string key) =>
        Pages.TryGetValue(page, out var p) && p.Selectors.TryGetValue(key, out var s) ? s
        : throw new KeyNotFoundException($"Seletor {Site}.{page}.{key} não existe no JSON v{Version}");
}

public sealed class SelectorRegistry
{
    private readonly ConcurrentDictionary<string, SelectorSet> _sets = new(StringComparer.OrdinalIgnoreCase);
    public SelectorRegistry(string directory)   // default: Path.Combine(AppContext.BaseDirectory, "Selectors")
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.selectors.json"))
        {
            var set = JsonSerializer.Deserialize<SelectorSet>(File.ReadAllText(file), Json)!;
            Validate(set, file);
            _sets[set.Site] = set;
        }
    }
    public SelectorSet Get(string site) => _sets.TryGetValue(site, out var s) ? s : throw new KeyNotFoundException($"Sem seletores para '{site}'");
    public IReadOnlyCollection<string> Sites => _sets.Keys.ToArray();
    private static void Validate(SelectorSet s, string file) { /* cada SelectorDef precisa de Css OU (Role+Name) OU Text; Url contém {keyword} na página search */ }
}

// Extensão: resolve um SelectorDef para ILocator sem XPath
public static class LocatorExtensions
{
    public static ILocator Locate(this IPage page, SelectorDef d) => d switch
    {
        { Role: not null } => page.GetByRole(Enum.Parse<AriaRole>(d.Role, true), new() { Name = d.Name, Exact = false }),
        { Text: not null } => page.GetByText(d.Text),
        { Css: not null }  => page.Locator(d.Css),
        _ => throw new InvalidOperationException("SelectorDef vazio"),
    };
}
```
> Os specs 02-02/02-03 referem-se a esta classe como `SelectorsProvider.Get("mercadolivre")`; o nome canônico é **`SelectorRegistry`** — manter um `using` alias ou ajustar aqueles specs na implementação.

**Validação dos seletores no dia 1** (procedimento obrigatório para toda hipótese marcada com `note`): `dotnet run --project tools/SelectorProbe -- rakumart search "fone tws"` (console app mínimo em `tools/`, ou teste Smoke) abre a página com `Headed`, para cada seletor `required` imprime `count = await page.Locate(def).CountAsync()` e falha se `count == 0`. Resultado é colado no PR que ajusta o JSON e incrementa `version`.

### 5. `HumanDelay` e `HumanBehavior` — `AntiBot/`

```csharp
public static class HumanDelay
{
    public static Task RandomAsync(int minMs, int maxMs, CancellationToken ct) =>
        Task.Delay(Random.Shared.Next(minMs, maxMs), ct);
    /// <summary>Distribuição log-normal truncada: maioria curta, cauda longa (mais humano que uniforme).</summary>
    public static int Sample(int minMs, int maxMs) { var u = Random.Shared.NextDouble(); var v = Math.Exp(-2.0 * u); return (int)(minMs + (maxMs - minMs) * (1 - v)); }
    public static Task Random(int minMs, int maxMs) => RandomAsync(minMs, maxMs, CancellationToken.None); // compat. com texto do agente
}

public static class HumanBehavior
{
    public static async Task ScrollLikeHumanAsync(IPage page, CancellationToken ct, int steps = 6)
    {
        for (var i = 0; i < steps; i++)
        {
            await page.Mouse.WheelAsync(0, Random.Shared.Next(250, 700));
            await HumanDelay.RandomAsync(300, 1200, ct);
        }
    }
    public static async Task MoveMouseAsync(IPage page, CancellationToken ct)
    {
        var vp = page.ViewportSize ?? new() { Width = 1366, Height = 768 };
        await page.Mouse.MoveAsync(Random.Shared.Next(50, vp.Width - 50), Random.Shared.Next(50, vp.Height - 50), new() { Steps = Random.Shared.Next(8, 25) });
    }
    public static async Task TypeLikeHumanAsync(ILocator input, string text, CancellationToken ct)
    {
        await input.ClickAsync();
        foreach (var ch in text) { await input.PressSequentiallyAsync(ch.ToString(), new() { Delay = Random.Shared.Next(60, 180) }); }
    }
}
```

### 6. `DomainThrottle` — token bucket no Redis (Lua atômico)

```csharp
public sealed class ThrottleOptions
{
    public const string Section = "Throttle";
    /// <summary>Chave = host. capacity = burst, refillPerSec = taxa sustentada.</summary>
    public Dictionary<string, BucketRule> Domains { get; init; } = new()
    {
        ["www.rakumart.com.br"]  = new(Capacity: 3, RefillPerSec: 0.5),   // ~1 req / 2 s
        ["pt.aliexpress.com"]    = new(Capacity: 2, RefillPerSec: 0.33),  // ~1 req / 3 s
        ["www.aliexpress.com"]   = new(Capacity: 2, RefillPerSec: 0.33),
    };
    public BucketRule Default { get; init; } = new(2, 0.25);
}
public sealed record BucketRule(int Capacity, double RefillPerSec);

public sealed class DomainThrottle(IConnectionMultiplexer redis, IOptions<ThrottleOptions> opt)
{
    // KEYS[1]=bucket key; ARGV[1]=capacity ARGV[2]=refill/s ARGV[3]=now(ms) ARGV[4]=tokens pedidos
    private const string Lua = """
        local b = redis.call('HMGET', KEYS[1], 'tokens', 'ts')
        local tokens = tonumber(b[1]); local ts = tonumber(b[2])
        local cap = tonumber(ARGV[1]); local rate = tonumber(ARGV[2]); local now = tonumber(ARGV[3]); local need = tonumber(ARGV[4])
        if tokens == nil then tokens = cap; ts = now end
        local delta = math.max(0, now - ts) / 1000.0
        tokens = math.min(cap, tokens + delta * rate)
        local allowed = 0
        if tokens >= need then tokens = tokens - need; allowed = 1 end
        redis.call('HSET', KEYS[1], 'tokens', tokens, 'ts', now)
        redis.call('PEXPIRE', KEYS[1], math.ceil(cap / rate * 1000) + 60000)
        return allowed
        """;

    public async Task WaitAsync(string domain, CancellationToken ct)
    {
        var rule = opt.Value.Domains.GetValueOrDefault(domain) ?? opt.Value.Default;
        while (!await TryTakeTokenAsync(domain, rule))
            await Task.Delay(Random.Shared.Next(800, 2500), ct);          // §5.3
    }

    public async Task<bool> TryTakeTokenAsync(string domain, BucketRule rule)
    {
        var db = redis.GetDatabase();
        var r = await db.ScriptEvaluateAsync(Lua, [new RedisKey($"throttle:{domain}")],
            [rule.Capacity, rule.RefillPerSec, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1]);
        return (int)r == 1;
    }
}
```
O bucket é **global por domínio** (compartilhado por réplicas e pelos 3 workers), exatamente o que §5.1/C1 pede. Se o Redis cair, `WaitAsync` faz fallback para um `SemaphoreSlim` local com delay fixo de `1/RefillPerSec` e loga warning (nunca deixa de limitar).

### 7. `BlockDetector`, `BlockSignal`, exceções

```csharp
public enum BlockSignal { None, SuspiciousEmpty, Captcha, LoginRedirect, HardBlock }

public sealed class BlockDetector(IOptions<BlockDetectorOptions> opt)
{
    public BlockSignal Inspect(IResponse? resp, string html, string finalUrl)
    {
        if (resp is { Status: 403 or 429 or 503 }) return BlockSignal.HardBlock;
        if (opt.Value.LoginUrlFragments.Any(f => finalUrl.Contains(f, StringComparison.OrdinalIgnoreCase))) return BlockSignal.LoginRedirect;
        if (opt.Value.CaptchaMarkers.Any(m => html.Contains(m, StringComparison.OrdinalIgnoreCase))) return BlockSignal.Captcha;
        if (html.Length < opt.Value.MinHtmlLength) return BlockSignal.SuspiciousEmpty;
        return BlockSignal.None;
    }
}
public sealed class BlockDetectorOptions
{
    public int MinHtmlLength { get; init; } = 2_000;
    public string[] CaptchaMarkers { get; init; } = ["captcha", "punish?x5secdata", "_____tmd_____", "baxia-dialog", "nc_1_n1z", "verify you are human"];
    public string[] LoginUrlFragments { get; init; } = ["/login", "/passport/", "/account/signin"];
}

public sealed class BlockedException(string domain, BlockSignal signal, string url, int? status)
    : Exception($"Bloqueio {signal} em {domain} ({status?.ToString() ?? "sem status"}) url={url}")
{
    public string Domain { get; } = domain; public BlockSignal Signal { get; } = signal; public string Url { get; } = url; public int? HttpStatus { get; } = status;
}
public sealed class ParseException(string site, string page, string detail, string? htmlSnippet = null)
    : Exception($"Parse falhou em {site}/{page}: {detail}") { public string? HtmlSnippet { get; } = htmlSnippet; }
```
`punish?x5secdata`/`_____tmd_____`/`baxia` são marcadores conhecidos do anti-bot Alibaba (AliExpress); a lista vem de `appsettings` e pode crescer sem deploy de código.

### 8. Resiliência — Polly v8 por domínio

```csharp
public sealed class ScrapeResiliencePipelines(IConnectionMultiplexer redis, ChinaMarketMetrics metrics, ILogger<ScrapeResiliencePipelines> log)
{
    private readonly ConcurrentDictionary<string, ResiliencePipeline> _byDomain = new();

    public ResiliencePipeline For(string domain) => _byDomain.GetOrAdd(domain, d => new ResiliencePipelineBuilder()
        .AddRetry(new()
        {
            ShouldHandle = new PredicateBuilder().Handle<PlaywrightException>().Handle<TimeoutException>().Handle<HttpRequestException>(),
            MaxRetryAttempts = 3, BackoffType = DelayBackoffType.Exponential, Delay = TimeSpan.FromSeconds(2), UseJitter = true,
            OnRetry = a => { log.LogWarning(a.Outcome.Exception, "Retry {N} em {Domain}", a.AttemptNumber, d); return default; },
        })
        .AddCircuitBreaker(new()
        {
            ShouldHandle = new PredicateBuilder().Handle<BlockedException>(),
            FailureRatio = 1.0, MinimumThroughput = 5, SamplingDuration = TimeSpan.FromMinutes(10),   // 5 bloqueios em 10 min
            BreakDuration = TimeSpan.FromMinutes(30),                                                // pausa 30 min (dobra via DomainCircuitState)
            StateProvider = new CircuitBreakerStateProvider(),
            OnOpened = a => DomainCircuitState.OpenAsync(redis, d, a.BreakDuration),
            OnClosed = _ => DomainCircuitState.CloseAsync(redis, d),
        })
        .AddTimeout(TimeSpan.FromMinutes(3))
        .Build());
}

/// <summary>Espelha o estado do breaker no Redis: sobrevive a restart e alimenta a tela de Operações.</summary>
public static class DomainCircuitState
{
    public static async Task OpenAsync(IConnectionMultiplexer redis, string domain, TimeSpan breakFor)
    {
        var db = redis.GetDatabase();
        var times = (int)await db.StringIncrementAsync($"circuit:{domain}:count");       // reincidência
        var effective = TimeSpan.FromTicks(breakFor.Ticks * (1L << Math.Min(times - 1, 2)));  // 30 → 60 → 120 min (teto §5.1 E3)
        await db.StringSetAsync($"circuit:{domain}:open_until", DateTimeOffset.UtcNow.Add(effective).ToUnixTimeSeconds(), effective);
        await db.KeyExpireAsync($"circuit:{domain}:count", TimeSpan.FromHours(24));
    }
    public static Task CloseAsync(IConnectionMultiplexer redis, string domain) => redis.GetDatabase().KeyDeleteAsync($"circuit:{domain}:open_until");
    public static async Task<DateTimeOffset?> OpenUntilAsync(IConnectionMultiplexer redis, string domain)
    { var v = await redis.GetDatabase().StringGetAsync($"circuit:{domain}:open_until"); return v.HasValue ? DateTimeOffset.FromUnixTimeSeconds((long)v) : null; }
}
```
Uso pelo scraper: `await pipelines.For(host).ExecuteAsync(async t => await visit.GotoAsync(page, url, opts, t), ct);`. Antes de iniciar um run, o worker (01-05) consulta `DomainCircuitState.OpenUntilAsync` e, se aberto, marca o `scrape_run` como `Blocked` sem abrir browser. `BlockedException` **não** entra no retry (seria insistir no bloqueio): ela sobe, o breaker conta, e a sessão é liberada como `Blocked` (01-02).

### 9. Registro — `DependencyInjection.cs`

```csharp
public static IServiceCollection AddChinaMarketScraping(this IServiceCollection s, IConfiguration cfg)
{
    s.Configure<BrowserOptions>(cfg.GetSection(BrowserOptions.Section));
    s.Configure<ThrottleOptions>(cfg.GetSection(ThrottleOptions.Section));
    s.Configure<BlockDetectorOptions>(cfg.GetSection("BlockDetector"));
    s.AddSingleton<IBrowserProvider, PlaywrightBrowserPool>();
    s.AddSingleton(_ => new SelectorRegistry(Path.Combine(AppContext.BaseDirectory, "Selectors")));
    s.AddSingleton<DomainThrottle>();
    s.AddSingleton<BlockDetector>();
    s.AddSingleton<ScrapeResiliencePipelines>();
    s.AddSingleton<PageVisit>();
    return s;   // ISessionManager é adicionado por AddChinaMarketSessions (01-02)
}
```
Pré-requisitos: `AddChinaMarketRedis` (00-06) e `AddChinaMarketTelemetry` (00-07) já chamados no `Program.cs` do worker.

## Critérios de aceite (Given/When/Then)

1. **Given** `ThrottleOptions` com `Capacity=3, RefillPerSec=1` para `x.test`, **When** 5 chamadas `TryTakeTokenAsync` imediatas, **Then** as 3 primeiras retornam `true`, as 2 seguintes `false`; **And** após 1 s uma nova chamada retorna `true`.
2. **Given** dois processos (duas instâncias de `DomainThrottle` no mesmo Redis), **When** consomem o mesmo domínio, **Then** o total de tokens concedidos por segundo respeita a regra (bucket compartilhado).
3. **Given** resposta 429 **ou** HTML contendo `baxia-dialog`, **When** `PageVisit.GotoAsync`, **Then** lança `BlockedException` com `Signal` correto e `metrics.PageTimeMs` registrado.
4. **Given** HTML de 900 bytes e status 200, **When** `Inspect`, **Then** `SuspiciousEmpty` e **nenhuma** exceção.
5. **Given** 5 `BlockedException` para `pt.aliexpress.com` em < 10 min, **When** 6ª chamada via `pipelines.For(...)`, **Then** lança `BrokenCircuitException` sem tocar o browser; Redis tem `circuit:pt.aliexpress.com:open_until` ≈ now+30 min; na reabertura seguinte ≈ +60 min.
6. **Given** `Selectors/rakumart.selectors.json` com um seletor sem `css`/`role`/`text`, **When** `new SelectorRegistry(dir)`, **Then** lança `InvalidDataException` apontando `site.page.key`.
7. **Given** `BrowserOptions.MaxContexts=2`, **When** 3 `NewContextAsync` concorrentes, **Then** a 3ª só retorna após o `DisposeAsync` de um context; `OpenContexts` nunca excede 2.
8. **Given** `grep -rn "Locator(\"\|XPath\|//div" src/ChinaMarket.Scraping.Core`, **Then** zero ocorrências fora de `LocatorExtensions` (seletores só via JSON).

## Testes

`tests/ChinaMarket.ScraperTests/Core/` (`[Trait("Category","ScrapingCore")]`, sem browser):

- `DomainThrottleTests` (Testcontainers Redis): cenários 1 e 2; `Fallback_sem_redis_ainda_limita`.
- `BlockDetectorTests` ([Theory] com `(status, html, url) → signal`): 403, 429, 503, marcador captcha, redirect `/login`, vazio, ok.
- `ScrapeResiliencePipelinesTests`: breaker abre após 5 `BlockedException`, `DomainCircuitState.OpenUntilAsync` dobra; `PlaywrightException` faz 3 retries e `BlockedException` faz 0.
- `SelectorRegistryTests`: carrega todos os `*.selectors.json` reais do projeto (garante que o JSON commitado é válido); `Get("inexistente")` lança.
- `HumanDelayTests`: `Sample(1500, 6000)` dentro do intervalo em 10 000 amostras; mediana < média (cauda longa).
- `PlaywrightBrowserPoolTests` (`[Trait("Category","Browser")]`, roda no CI porque a imagem tem Chromium): cenário 7 e `Browser_relancado_apos_disconnect` (fecha o browser à força e chama `GetBrowserAsync` de novo).

Exemplo:
```csharp
[Theory]
[InlineData(403, "<html>ok</html>", "https://x/", BlockSignal.HardBlock)]
[InlineData(200, "<html><div class='baxia-dialog'></div>...(3k)</html>", "https://x/", BlockSignal.Captcha)]
[InlineData(200, "<html>short</html>", "https://x/", BlockSignal.SuspiciousEmpty)]
[InlineData(200, "...(3k)", "https://x/passport/login", BlockSignal.LoginRedirect)]
public void Inspect_classifica(int status, string html, string url, BlockSignal expected)
{
    var resp = Substitute.For<IResponse>(); resp.Status.Returns(status);
    new BlockDetector(Options.Create(new BlockDetectorOptions())).Inspect(resp, Pad(html), url).Should().Be(expected);
}
```

## Definition of Done (checklist)

- [ ] `IScraper<TResult>`, `ScrapeContext`, `ScrapeLimits`, `IScrapeProgress`, `PageVisit` em `Abstractions/`
- [ ] `IBrowserProvider`/`PlaywrightBrowserPool` singleton com `MaxContexts`, perfis `Headless|HeadlessNew|Headed`, relançamento após disconnect, tracing em falha
- [ ] `SelectorRegistry` + `SelectorSchema.json` + `LocatorExtensions` sem XPath; JSONs copiados para o output
- [ ] `HumanDelay`/`HumanBehavior`; `DomainThrottle` com Lua atômico e fallback local; `ThrottleOptions` em `appsettings`
- [ ] `BlockDetector`/`BlockSignal`/`BlockedException`/`ParseException`; marcadores configuráveis
- [ ] `ScrapeResiliencePipelines` (retry + breaker por domínio) e `DomainCircuitState` no Redis com dobra 30→60→120 min
- [ ] `AddChinaMarketScraping` registrado; `dotnet build -warnaserror` verde
- [ ] Testes `Category=ScrapingCore` e `Category=Browser` verdes no CI (imagem Playwright)
- [ ] Ferramenta/teste `SelectorProbe` documentado no README do projeto para validar hipóteses de seletor no dia 1

## Riscos e observações

- **`--headless=new` vs `Headless=true`**: no Playwright 1.49 o headless padrão do Chromium já é o "new headless" em alguns canais; manter o arg explícito e validar com `navigator.userAgent` (não deve conter `HeadlessChrome`). Se contiver, o fingerprint (01-02) sobrescreve o UA.
- **1 browser por worker**: um crash do Chromium derruba todos os contexts do processo; o pool relança, mas runs em andamento falham — o worker (01-05) trata `PlaywrightException` como falha de run com retry da mensagem.
- **Token bucket muito conservador** atrasa a coleta (Rakumart ~2 s/página → 5 páginas × 5 keywords × 10 categorias ≈ 8 min só de throttle). Aceitável para 1 run a cada 6 h; ajustar `ThrottleOptions` sem deploy.
- **Breaker em memória + Redis**: o estado Polly é por processo; o espelho Redis serve para decisão pré-run e UI. Dois workers podem abrir breakers independentes — comportamento desejado (cada um conta seus bloqueios), mas a pausa efetiva é a do Redis (mais conservadora).
- **Marcadores de CAPTCHA por substring** geram falso positivo em páginas que mencionam "captcha" em texto (raro em páginas de produto). Se acontecer, trocar o marcador por seletor CSS específico no JSON do site.

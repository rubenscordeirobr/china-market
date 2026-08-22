# 01 — Anti-bot avançado: fingerprints coerentes, navegação orgânica e política por site

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | playwright-scraper |
| Depende de | 01-02 (SessionManager/ProxyPool), 01-03 (BlockDetector/DomainThrottle), 02-03 (scraper Shopee), 05-02 (Purchase Worker usa `ISessionManager`) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Elevar a Camada 1 (identidade) e a Camada 3 (comportamento) da estratégia anti-bot (§5.1) de "funcional" para "coerente e auditável": cada identidade passa a ter um **fingerprint completo e internamente consistente** (UA ↔ plataforma ↔ viewport ↔ WebGL ↔ fontes ↔ timezone), os *stealth scripts* são revisados contra detectores públicos, a navegação deixa de ser "URL direta sempre" e passa a seguir trilhas orgânicas (home → busca → produto), o ritmo de digitação/scroll imita humanos e o volume diário por conta passa a ser controlado e rotacionado. Toda a política de §5.2 deixa de estar espalhada em constantes e vira `SitePolicyOptions` por site, carregada de `appsettings`.

## Contexto (trechos da arquitetura relevantes)

- §5.1 Camada 1: "Fingerprint coerente: UA · viewport · timezone America/Sao_Paulo · locale pt-BR · WebGL · fontes"; "Plugin stealth: patch navigator.webdriver, chrome.runtime, permissions".
- §5.1 Camada 3: "Jitter humano: delays 1,5–6 s, scroll, mouse move, digitação com ritmo"; "Horários plausíveis, volume diário limitado por conta"; "Navegação orgânica: home → busca → produto, não URL direta sempre".
- §5.1 Camada 4: "Rotação de conta quando requests_count > limite".
- §5.2 Política por site: ML ≤ 1 req/3 s (API oficial preferida); Shopee `--headless=new`, ≤ 300 páginas/dia/conta, interceptar `/api/v4/search/search_items`; AliExpress cookie `aep_usuc_f` BRL + solver de slider; Rakumart sessão única com IP fixo.
- §5.3 `PlaywrightSessionFactory.CreateContextAsync` já aplica UA/viewport/locale/timezone/geolocation/proxy/storageState e `StealthScripts.Default`. Regra: "Uma identidade = (conta, fingerprint, proxy sticky, storageState); nunca misturar".
- §2.1 `BOT_SESSION.fingerprint jsonb`, `BOT_SESSION.requests_count`, `PLATFORM_ACCOUNT.status`.
- Agente `playwright-scraper`: "Antes de cada navegação: `throttle.WaitAsync` + `HumanDelay.Random(1500, 6000)`"; seletores só em JSON.

## Escopo — dentro / fora

**Dentro**
- `FingerprintProfile` (record) + `FingerprintCatalog` com perfis coerentes versionados em `Resources/fingerprints.json`.
- `StealthScripts` revisado (webdriver, `chrome.runtime`, `permissions.query`, `plugins`/`mimeTypes`, `languages`, WebGL vendor/renderer, `hardwareConcurrency`, `deviceMemory`, `outerWidth/Height`, iframe `contentWindow`).
- `HumanBehavior` (digitação com ritmo, scroll em etapas, mouse em curva Bézier, pausas de leitura).
- `OrganicNavigator` com trilhas por site (home → busca → resultado → produto) e probabilidade de atalho.
- `SitePolicyOptions` (por `PlatformCode`) + `DailyBudget` (Redis) + rotação de identidade.
- Testes `Category=Detector` contra bot.sannysoft.com e creepjs, gated por `ANTIBOT_DETECTOR=1`.

**Fora**
- Circuit breaker e health de proxy (06-02); solver de CAPTCHA (06-04); smoke test de seletores (06-03).
- Novos scrapers ou mudanças de parser.

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Modelo de fingerprint coerente

`src/ChinaMarket.Scraping.Core/AntiBot/FingerprintProfile.cs`
```csharp
namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>Conjunto internamente consistente de características de navegador. Nunca combine campos de perfis diferentes.</summary>
public sealed record FingerprintProfile(
    string Id,                 // "win11-chrome-131-1920"
    string UserAgent,
    string Platform,           // "Win32" | "MacIntel" | "Linux x86_64"
    string[] UaBrands,         // Sec-CH-UA: ["Chromium;131", "Google Chrome;131", "Not_A Brand;24"]
    int Width, int Height,     // viewport
    int ScreenWidth, int ScreenHeight,
    double DeviceScaleFactor,
    int HardwareConcurrency,   // 4 | 8 | 12
    int DeviceMemory,          // 4 | 8 | 16
    string WebGlVendor,        // "Google Inc. (NVIDIA)"
    string WebGlRenderer,      // "ANGLE (NVIDIA, NVIDIA GeForce GTX 1650 Direct3D11 vs_5_0 ps_5_0, D3D11)"
    string[] Fonts,            // subconjunto plausível por SO
    string TimezoneId,         // sempre "America/Sao_Paulo"
    string Locale,             // sempre "pt-BR"
    string[] Languages)        // ["pt-BR","pt","en-US","en"]
{
    public bool IsCoherent() =>
        (Platform == "Win32" && UserAgent.Contains("Windows NT") && WebGlRenderer.Contains("Direct3D"))
     || (Platform == "MacIntel" && UserAgent.Contains("Macintosh") && WebGlRenderer.Contains("Apple"))
     || (Platform == "Linux x86_64" && UserAgent.Contains("X11; Linux"));
}
```

`src/ChinaMarket.Scraping.Core/Resources/fingerprints.json` — mínimo 12 perfis (8 Windows, 3 macOS, 1 Linux), Chrome 129–131, viewports 1366×768, 1536×864, 1920×1080, 2560×1440 (DPR 1 ou 1.25). Cada perfil tem `fonts` específico do SO (Windows: Segoe UI, Calibri, Arial, Tahoma…; macOS: Helvetica Neue, SF Pro, Menlo…). Adicionar ao `.csproj` como `EmbeddedResource`.

`src/ChinaMarket.Scraping.Core/AntiBot/FingerprintCatalog.cs`
```csharp
public sealed class FingerprintCatalog : IFingerprintStore
{
    private readonly IReadOnlyList<FingerprintProfile> _profiles;

    public FingerprintCatalog()
    {
        using var s = typeof(FingerprintCatalog).Assembly
            .GetManifestResourceStream("ChinaMarket.Scraping.Core.Resources.fingerprints.json")!;
        _profiles = JsonSerializer.Deserialize<List<FingerprintProfile>>(s, JsonDefaults.Web)!
            .Where(p => p.IsCoherent()).ToList();
        if (_profiles.Count < 10) throw new InvalidOperationException("Catálogo de fingerprints insuficiente");
    }

    /// <summary>Determinístico por conta: a mesma conta recebe sempre o mesmo perfil (identidade estável).</summary>
    public FingerprintProfile ForAccount(int platformAccountId) =>
        _profiles[Math.Abs(HashCode.Combine(platformAccountId, "fp-v2")) % _profiles.Count];

    public FingerprintProfile Rotate(FingerprintProfile current) =>
        _profiles.Where(p => p.Id != current.Id && p.Platform == current.Platform).OrderBy(_ => Random.Shared.Next()).First();
}
```

### 2. Aplicar o perfil no `PlaywrightSessionFactory` (alterar o existente de 01-02)

`src/ChinaMarket.Scraping.Core/Sessions/PlaywrightSessionFactory.cs` — trocar `UserAgent/ViewportSize` por todos os campos do perfil:
```csharp
var fp = s.Fingerprint;                     // FingerprintProfile desserializado de bot_session.fingerprint
var ctx = await browser.NewContextAsync(new()
{
    UserAgent = fp.UserAgent,
    ViewportSize = new() { Width = fp.Width, Height = fp.Height },
    ScreenSize = new() { Width = fp.ScreenWidth, Height = fp.ScreenHeight },
    DeviceScaleFactor = (float)fp.DeviceScaleFactor,
    Locale = fp.Locale, TimezoneId = fp.TimezoneId,
    Geolocation = new() { Latitude = -27.10, Longitude = -52.61 }, Permissions = ["geolocation"],
    Proxy = s.Proxy is null ? null : new() { Server = s.Proxy.Url, Username = s.Proxy.User, Password = s.Proxy.Pass },
    StorageState = s.StorageStateJson is null ? null : protector.Unprotect(s.StorageStateJson),
    ExtraHTTPHeaders = new Dictionary<string, string>
    {
        ["Accept-Language"] = string.Join(",", fp.Languages.Select((l, i) => i == 0 ? l : $"{l};q={1 - 0.1 * i:0.0}")),
        ["Sec-CH-UA-Platform"] = $"\"{(fp.Platform == "Win32" ? "Windows" : fp.Platform == "MacIntel" ? "macOS" : "Linux")}\"",
    }
});
await ctx.AddInitScriptAsync(StealthScripts.Render(fp));
```
Lançamento do Chromium com `Args = ["--disable-blink-features=AutomationControlled", "--headless=new"]` (Shopee/ML) conforme `SitePolicy.HeadlessMode`.

### 3. Stealth scripts revisados e parametrizados

`src/ChinaMarket.Scraping.Core/AntiBot/StealthScripts.cs` — `Render(FingerprintProfile fp)` devolve um único script (template em `Resources/stealth.js` com placeholders `__HW__`, `__MEM__`, `__VENDOR__`, `__RENDERER__`, `__LANGS__`, `__PLATFORM__`). Patches obrigatórios:

```javascript
// Resources/stealth.js (trecho)
Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
Object.defineProperty(navigator, 'platform', { get: () => '__PLATFORM__' });
Object.defineProperty(navigator, 'languages', { get: () => __LANGS__ });
Object.defineProperty(navigator, 'hardwareConcurrency', { get: () => __HW__ });
Object.defineProperty(navigator, 'deviceMemory', { get: () => __MEM__ });
window.chrome = window.chrome || { runtime: {}, loadTimes() {}, csi() {}, app: {} };
const q = window.navigator.permissions.query.bind(navigator.permissions);
navigator.permissions.query = p => p.name === 'notifications'
  ? Promise.resolve({ state: Notification.permission }) : q(p);
const getParam = WebGLRenderingContext.prototype.getParameter;
WebGLRenderingContext.prototype.getParameter = function (p) {
  if (p === 37445) return '__VENDOR__';   // UNMASKED_VENDOR_WEBGL
  if (p === 37446) return '__RENDERER__'; // UNMASKED_RENDERER_WEBGL
  return getParam.call(this, p);
};
// plugins/mimeTypes não-vazios (PDF viewer), outerWidth/Height coerentes, iframe.contentWindow patch
```
Regra: o script nunca deve lançar exceção (envolver em `try/catch` por bloco) e `Function.prototype.toString` dos patches deve devolver `"function getParameter() { [native code] }"` (patch de `toString`).

### 4. Comportamento humano

`src/ChinaMarket.Scraping.Core/AntiBot/HumanBehavior.cs`
```csharp
public static class HumanBehavior
{
    public static Task ReadingPauseAsync(CancellationToken ct) =>
        Task.Delay(Jitter.Gaussian(meanMs: 3200, stdMs: 1100, min: 1500, max: 6000), ct);

    public static async Task TypeAsync(ILocator input, string text, CancellationToken ct)
    {
        await input.ClickAsync();
        foreach (var ch in text)
        {
            await input.PressSequentiallyAsync(ch.ToString(), new() { Delay = Jitter.Gaussian(95, 40, 40, 260) });
            if (Random.Shared.NextDouble() < 0.04) { await Task.Delay(Random.Shared.Next(350, 900), ct); } // hesitação
        }
        if (Random.Shared.NextDouble() < 0.07) { await input.PressAsync("Backspace"); await input.PressSequentiallyAsync(text[^1..]); } // erro+correção
    }

    public static async Task ScrollAsync(IPage page, int steps, CancellationToken ct)
    {
        for (var i = 0; i < steps; i++)
        {
            await page.Mouse.WheelAsync(0, Random.Shared.Next(250, 700));
            await Task.Delay(Jitter.Gaussian(650, 250, 200, 1500), ct);
        }
    }

    public static async Task MoveMouseAsync(IPage page, float toX, float toY)
    {
        // curva Bézier quadrática com 12–20 passos a partir da posição atual armazenada em page-scoped state
    }
}
```
`Jitter.Gaussian` em `AntiBot/Jitter.cs` (Box-Muller, clamp). Substituir usos de `HumanDelay.Random(1500, 6000)` por `HumanBehavior.ReadingPauseAsync`.

### 5. Navegação orgânica

`src/ChinaMarket.Scraping.Core/AntiBot/OrganicNavigator.cs` — recebe `SitePolicy`, `selectors.{site}.json` (chaves `home.searchBox`, `search.resultCard`) e decide trilha:

```csharp
public async Task<IPage> OpenProductAsync(IBrowserContext ctx, ProductTarget t, CancellationToken ct)
{
    var page = await ctx.NewPageAsync();
    var direct = Random.Shared.NextDouble() < policy.DirectUrlProbability;  // ex.: 0.25
    if (direct || t.SearchQuery is null) { await GotoAsync(page, t.Url, ct); return page; }

    await GotoAsync(page, policy.HomeUrl, ct);                      // 1. home
    await HumanBehavior.ReadingPauseAsync(ct);
    await HumanBehavior.TypeAsync(page.Locator(sel["home.searchBox"]), t.SearchQuery, ct);
    await page.Keyboard.PressAsync("Enter");                         // 2. busca
    await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
    await HumanBehavior.ScrollAsync(page, Random.Shared.Next(1, 4), ct);
    var card = page.Locator(sel["search.resultCard"]).Filter(new() { Has = page.Locator($"a[href*='{t.ExternalId}']") });
    if (await card.CountAsync() > 0) { await card.First.ClickAsync(); }   // 3. clique no resultado
    else { await GotoAsync(page, t.Url, ct); }                            // fallback: URL direta
    await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
    return page;
}
```
`GotoAsync` = `throttle.WaitAsync(domain)` + `page.GotoAsync(url, { WaitUntil = DOMContentLoaded })` + `BlockDetector.Inspect` + incremento de `DailyBudget`. `ProductTarget.SearchQuery` vem de `title_normalized` truncado a 5 tokens.

### 6. `SitePolicyOptions` (§5.2 codificada)

`src/ChinaMarket.Scraping.Core/AntiBot/SitePolicy.cs`
```csharp
public sealed class SitePolicyOptions { public Dictionary<string, SitePolicy> Sites { get; set; } = new(); }

public sealed record SitePolicy
{
    public string HomeUrl { get; init; } = "";
    public double MinSecondsBetweenRequests { get; init; } = 3;   // ML: 3
    public int MaxPagesPerDayPerAccount { get; init; } = 300;      // Shopee: 300
    public int MaxRequestsPerSession { get; init; } = 120;         // rotação de identidade
    public double DirectUrlProbability { get; init; } = 0.25;
    public string HeadlessMode { get; init; } = "new";             // "new" | "headed"
    public ProxyKind ProxyKind { get; init; } = ProxyKind.ResidentialBr; // ResidentialBr | ResidentialBrUs | FixedIp
    public bool RequiresLogin { get; init; }
    public TimeOnly ActiveFrom { get; init; } = new(7, 0);         // horários plausíveis (BRT)
    public TimeOnly ActiveUntil { get; init; } = new(23, 30);
    public Dictionary<string, string> FixedCookies { get; init; } = new(); // AliExpress: aep_usuc_f
    public bool PreferOfficialApi { get; init; }                   // ML
}
```
`appsettings.json` (Scraping.Core é lib; chave lida pelos 3 workers):
```json
"SitePolicies": { "Sites": {
  "MERCADOLIVRE": { "HomeUrl": "https://www.mercadolivre.com.br", "MinSecondsBetweenRequests": 3, "PreferOfficialApi": true, "ProxyKind": "ResidentialBr" },
  "SHOPEE":       { "HomeUrl": "https://shopee.com.br", "MaxPagesPerDayPerAccount": 300, "RequiresLogin": true, "HeadlessMode": "new", "MaxRequestsPerSession": 80 },
  "ALIEXPRESS":   { "HomeUrl": "https://pt.aliexpress.com", "ProxyKind": "ResidentialBrUs", "FixedCookies": { "aep_usuc_f": "site=bra&c_tp=BRL&region=BR&b_locale=pt_BR" } },
  "RAKUMART":     { "HomeUrl": "https://www.rakumart.com.br", "ProxyKind": "FixedIp", "DirectUrlProbability": 0.6, "MinSecondsBetweenRequests": 2 }
}}
```
Registrar `services.Configure<SitePolicyOptions>(cfg.GetSection("SitePolicies"))` e validar no startup (`ValidateOnStart`, todas as `PlatformCode` presentes).

### 7. Orçamento diário e rotação de identidade

`src/ChinaMarket.Scraping.Core/AntiBot/DailyBudget.cs` — chave Redis `budget:{platform}:{accountId}:{yyyyMMdd}` com `INCR` + `EXPIRE 26h`. `TryConsumeAsync` devolve `false` ao atingir `MaxPagesPerDayPerAccount`; o `SessionManager.AcquireAsync` então escolhe outra conta `status='active'` com orçamento disponível ou lança `NoCapacityException` (o consumer faz `Redeliver` para daqui a 1h). `ReleaseAsync` incrementa `bot_session.requests_count`; ao exceder `MaxRequestsPerSession`, marca `bot_session.status='retired'`, persiste `storageState` e, se `outcome == Blocked`, chama `FingerprintCatalog.Rotate` para a próxima sessão da conta (mesmo SO para não invalidar cookies). Fora de `ActiveFrom..ActiveUntil`, `AcquireAsync` aguarda (`Task.Delay` até a janela) salvo `SessionPurpose.Purchase`.

### 8. Testes contra detectores públicos (gated)

`tests/ChinaMarket.ScraperTests/AntiBot/DetectorTests.cs` — `[Trait("Category","Detector")]`, `Skip` quando `ANTIBOT_DETECTOR != "1"`. Abre `https://bot.sannysoft.com` e `https://abrahamjuliot.github.io/creepjs/`, salva screenshot em `test-results/detector/`, e faz asserts: sannysoft sem células `.failed` nas linhas `WebDriver`, `Chrome`, `Permissions`, `Plugins Length`, `Languages`, `WebGL Vendor`, `WebGL Renderer`; creepjs `trust score` (texto `.trust-score`) ≥ 60% e `headless` = false.

## Critérios de aceite (Given/When/Then)

1. **Given** uma `PlatformAccount` id=7, **When** `AcquireAsync` é chamado 10 vezes em dias diferentes, **Then** o `fingerprint` salvo em `bot_session` é sempre o mesmo `Id` de perfil (identidade estável), salvo após `outcome=Blocked`.
2. **Given** qualquer perfil do catálogo, **When** `IsCoherent()` é avaliado, **Then** retorna `true`; um perfil com UA Windows e renderer "Apple M1" é rejeitado no carregamento.
3. **Given** `ANTIBOT_DETECTOR=1`, **When** `DetectorTests` roda, **Then** sannysoft não apresenta falha nas 7 linhas listadas e creepjs reporta `headless=false`.
4. **Given** Shopee com 300 páginas já consumidas hoje pela conta A e conta B disponível, **When** `AcquireAsync(SHOPEE, Scrape)`, **Then** a sessão devolvida usa a conta B; sem contas, lança `NoCapacityException`.
5. **Given** `DirectUrlProbability=0`, **When** `OpenProductAsync` roda contra fixture local (servidor Kestrel de teste), **Then** as requisições observadas são, em ordem, `/`, `/search?q=…`, `/produto/{id}`.
6. **Given** `TypeAsync("fone tws")`, **When** medido o intervalo entre `keydown`s, **Then** nenhum intervalo é idêntico ao anterior e todos estão em [40, 260] ms (exceto hesitações).
7. **Given** horário 03:00 BRT e `SessionPurpose.Scrape`, **When** `AcquireAsync`, **Then** o método aguarda até `ActiveFrom`; com `SessionPurpose.Purchase` prossegue imediatamente.

## Testes

- `tests/ChinaMarket.ScraperTests/AntiBot/FingerprintCatalogTests.cs`: carga do catálogo, coerência, determinismo por conta, `Rotate` mantém SO.
- `tests/ChinaMarket.ScraperTests/AntiBot/StealthScriptsTests.cs`: Playwright local contra `about:blank` + `page.EvaluateAsync` verifica `navigator.webdriver === undefined`, `hardwareConcurrency`, WebGL vendor/renderer, `toString` nativo.
- `tests/ChinaMarket.ScraperTests/AntiBot/OrganicNavigatorTests.cs`: servidor de fixtures (`WebApplicationFactory` mínimo servindo HTML estático) e assert de ordem das rotas.
- `tests/ChinaMarket.UnitTests/Scraping/DailyBudgetTests.cs`: Testcontainers Redis; limite, virada de dia, rotação de conta.
- `tests/ChinaMarket.UnitTests/Scraping/SitePolicyOptionsTests.cs`: binding de `appsettings` e validação de startup.
- `DetectorTests` (`Category=Detector`) gated por env; excluído do CI (`--filter Category!=Smoke&Category!=Detector`).

## Definition of Done (checklist)

- [ ] `fingerprints.json` com ≥ 12 perfis coerentes e `FingerprintCatalog` determinístico por conta
- [ ] `PlaywrightSessionFactory` aplica todos os campos do perfil + `Sec-CH-UA-Platform` + `--disable-blink-features=AutomationControlled`
- [ ] `stealth.js` parametrizado, sem exceções, `toString` nativo; `StealthScriptsTests` verde
- [ ] `HumanBehavior` (digitação, scroll, mouse, pausa gaussiana) substitui `HumanDelay` em todos os scrapers
- [ ] `OrganicNavigator` usado por Supplier, Marketplace e Purchase workers; seletores `home.searchBox`/`search.resultCard` adicionados aos 4 `selectors.*.json`
- [ ] `SitePolicyOptions` com os 4 sites, `ValidateOnStart`, sem constante de limite restante no código (`grep -rn "300\|TimeSpan.FromSeconds(3)" src/ChinaMarket.Scraping.Core` limpo)
- [ ] `DailyBudget` + rotação de conta/sessão + janela de horário implementados e testados
- [ ] `DetectorTests` passando localmente com `ANTIBOT_DETECTOR=1` (screenshot anexado ao PR)
- [ ] `dotnet test tests/ChinaMarket.ScraperTests --filter "Category!=Smoke&Category!=Detector"` verde

## Riscos e observações

- **Perfis desatualizados**: versões de Chrome envelhecem em ~6 semanas; o smoke diário (06-03) deve alertar se a versão major do UA do catálogo ficar > 2 atrás do Chromium empacotado na imagem Playwright. Atualizar `fingerprints.json` é tarefa de manutenção mensal.
- **Trocar fingerprint invalida cookies**: Shopee vincula sessão a fingerprint; por isso `Rotate` mantém o SO e só roda após bloqueio. Após rotação, forçar novo login.
- **Headed vs headless**: `--headless=new` resolve a maioria dos detectores; se Shopee continuar bloqueando, `HeadlessMode="headed"` + Xvfb na imagem do worker (já previsto em 06-04 para noVNC).
- **Detectores públicos não são oráculo**: passar no sannysoft não garante passar no Akamai/Shopee; a métrica real é `block_rate_by_proxy` (06-02/06-05).
- **Tempo de scrape aumenta ~2,5×** com navegação orgânica; ajustar `cron` dos `scrape_job` (fornecedores a cada 8h em vez de 6h) se o SLA de frescor permitir.

# 01-02 — SessionManager: contas, proxies, fingerprints, storageState criptografado e stealth

| Campo | Valor |
|---|---|
| Fase | 01 — Sourcing |
| Agente | playwright-scraper |
| Depende de | 00-03 (entidades `Proxy`, `PlatformAccount`, `BotSession`, enums `ProxyType`/`SessionStatus`/`AccountStatus`), 00-06 (Redis), 00-07 (`ChinaMarketMetrics`), 01-01 (`IBrowserProvider`, `BlockSignal`, `BlockedException`) |
| Estimativa | 3d |
| Status | done |

## Objetivo

Implementar `ISessionManager`/`SessionManager` em `ChinaMarket.Scraping.Core/Sessions`: dado `(PlatformCode, SessionPurpose)`, escolhe uma `platform_account` apta (ou anônima para scraping), um `proxy` pelo `health_score`, um fingerprint coerente (pt-BR / `America/Sao_Paulo`) e o `storageState` persistido (cifrado via `IDataProtector`), cria o `IBrowserContext` com stealth init script, e ao liberar (`ReleaseAsync`) persiste cookies, atualiza `requests_count`, aplica cooldown/rotação e ajusta o `health_score` do proxy conforme o `SessionOutcome`. Inclui `IProxyPool`, `IFingerprintStore`, `ISessionStateStore` e métricas.

## Contexto (trechos da arquitetura relevantes)

- §1.1 Session Manager: "Gerencia `storageState`, proxies, fingerprints, cooldowns por domínio".
- §2.1/§2.2: `PROXY { host, port, type, country, health_score, last_used_at, banned_until }`, `PLATFORM_ACCOUNT { login_encrypted, secret_ref, status, last_login_ok }`, `BOT_SESSION { platform_account_id, proxy_id, storage_state_encrypted, fingerprint, status, requests_count, expires_at }`. 00-03: `StorageStateEncrypted: string?` (texto cifrado), `Fingerprint: JsonDocument`.
- §4.1: "SM: Escolhe conta + proxy saudável + fingerprint — Carrega storageState (cookies)"; "W->>SM: Persiste novo storageState".
- §4.3: "`storage_state` criptografado com Data Protection API"; "Segredos: Credenciais em Azure Key Vault / HashiCorp Vault" (`secret_ref`).
- §5.1 L1: "Fingerprint coerente: UA · viewport · timezone America/Sao_Paulo · locale pt-BR · WebGL · fontes"; "Plugin stealth: patch navigator.webdriver, chrome.runtime, permissions". L2: "Proxies residenciais BR/US para AliExpress; Rakumart = IP fixo confiável"; "Sticky session: mesmo IP por sessão por ≥ 30 min"; "Health score por proxy; quarentena ao detectar bloqueio". L4: "storageState por conta/plataforma, criptografado no DB"; "Rotação de conta quando `requests_count` > limite".
- §5.3: assinatura de `ISessionManager` (`AcquireAsync(platform, purpose, ct)`, `ReleaseAsync(session, outcome, ct)`) e `PlaywrightSessionFactory.CreateContextAsync` com `Locale`, `TimezoneId`, `Geolocation`, `Proxy`, `StorageState`, `ExtraHTTPHeaders`, `AddInitScriptAsync(StealthScripts.Default)`. "Uma identidade = (conta, fingerprint, proxy sticky, storageState); nunca misturar cookies de uma identidade com IP de outra."
- §5.2: Rakumart "Sessão única com IP fixo"; AliExpress "proxy residencial".

## Escopo — dentro / fora

**Dentro**
- `Sessions/`: `ISessionManager`, `SessionManager`, `SessionPurpose`, `SessionOutcome`, `BotSessionLease`, `SessionOptions`.
- `Proxies/`: `IProxyPool`, `DbProxyPool`, `ProxyHealth` (regras de score), `ProxyOptions`, importador de lista (`proxies.json`/env).
- `Fingerprints/`: `IFingerprintStore`, `JsonFingerprintStore`, `Fingerprints/profiles.pt-BR.json` (≥ 12 perfis), `BrowserFingerprint`.
- `State/`: `ISessionStateStore`, `DbSessionStateStore` (cifra/decifra com `IDataProtector`), `StealthScripts`.
- `PlaywrightSessionFactory` (cria o `IBrowserContext`).
- Data Protection com chaves persistidas no Postgres (`DataProtectionKey` table via EF) para Web e Workers compartilharem o mesmo anel de chaves.
- Métricas: `sessions_acquired`, `proxy_health`, `session_release_outcome`.

**Fora**
- Login automatizado nos sites (o `Purchase Bot`, fase 05, implementa `ILoginFlow` por site; aqui só detectamos sessão expirada e marcamos `AccountStatus.NeedsLogin`). Solver de CAPTCHA (01-04/06). Compra de proxies/integração com provedor (config manual de lista; API do provedor na fase 06). UI de saúde de proxies (fase 04/06 — aqui só o `ScrapeOpsService.GetProxyHealthAsync` fica viável).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Contratos — `Sessions/ISessionManager.cs`

```csharp
namespace ChinaMarket.Scraping.Core.Sessions;

public enum SessionPurpose { Scrape, Purchase, SmokeTest }
public enum SessionOutcome { Ok, Blocked, Suspicious, NetworkError, SessionExpired, Cancelled }

public interface ISessionManager
{
    Task<BotSessionLease> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct);
    Task ReleaseAsync(BotSessionLease lease, SessionOutcome outcome, CancellationToken ct);
}

/// <summary>Identidade completa emprestada a um worker: (conta?, proxy?, fingerprint, context). Descartar SEMPRE via ReleaseAsync (try/finally).</summary>
public sealed class BotSessionLease : IAsyncDisposable
{
    public required Guid SessionId { get; init; }
    public required PlatformCode Platform { get; init; }
    public int? PlatformAccountId { get; init; }
    public int? ProxyId { get; init; }
    public required BrowserFingerprint Fingerprint { get; init; }
    public required IBrowserContext Context { get; init; }
    public int RequestsAtAcquire { get; init; }
    public DateTimeOffset AcquiredAt { get; } = DateTimeOffset.UtcNow;
    internal Func<ValueTask>? OnDispose { get; set; }
    public ValueTask DisposeAsync() => OnDispose?.Invoke() ?? ValueTask.CompletedTask;  // fecha o context se o chamador esqueceu Release
}
```

`SessionOptions` (`appsettings` seção `Sessions`):
```csharp
public sealed class SessionOptions
{
    public const string Section = "Sessions";
    public int MaxRequestsPerSession { get; init; } = 400;          // rotação (§5.1 D3)
    public TimeSpan SessionTtl { get; init; } = TimeSpan.FromHours(12);
    public TimeSpan StickyMin { get; init; } = TimeSpan.FromMinutes(30);   // mesmo IP ≥ 30 min (§5.1 B3)
    public TimeSpan AccountCooldownAfterBlock { get; init; } = TimeSpan.FromHours(2);
    public Dictionary<string, PlatformSessionPolicy> Platforms { get; init; } = new()
    {
        ["Rakumart"]   = new(RequiresProxy: false, ProxyCountry: null, RequiresAccount: false),
        ["AliExpress"] = new(RequiresProxy: true,  ProxyCountry: "BR",  RequiresAccount: false),
        ["Shopee"]     = new(RequiresProxy: true,  ProxyCountry: "BR",  RequiresAccount: true),
        ["MercadoLivre"] = new(RequiresProxy: true, ProxyCountry: "BR", RequiresAccount: false),
    };
}
public sealed record PlatformSessionPolicy(bool RequiresProxy, string? ProxyCountry, bool RequiresAccount);
```
Para `SessionPurpose.Purchase` a conta é sempre obrigatória (sobrescreve `RequiresAccount`).

### 2. Proxy pool — `Proxies/`

```csharp
public interface IProxyPool
{
    Task<Proxy?> LeaseAsync(string? country, CancellationToken ct);                   // melhor health_score não banido, round-robin por last_used_at
    Task ReportAsync(int proxyId, SessionOutcome outcome, CancellationToken ct);       // ajusta health_score / banned_until
    Task<IReadOnlyList<ProxyHealthRow>> SnapshotAsync(CancellationToken ct);            // para tela de Operações
}

public sealed class DbProxyPool(IDbContextFactory<AppDbContext> factory, IConnectionMultiplexer redis, IOptions<ProxyOptions> opt, ChinaMarketMetrics metrics) : IProxyPool
{
    public async Task<Proxy?> LeaseAsync(string? country, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var q = db.Proxies.Where(p => p.HealthScore >= opt.Value.MinHealthToLease && (p.BannedUntil == null || p.BannedUntil < now));
        if (country is not null) q = q.Where(p => p.Country == country);
        // Lock leve no Redis evita dois workers pegarem o mesmo IP ao mesmo tempo (identidade única por IP)
        foreach (var p in await q.OrderByDescending(p => p.HealthScore).ThenBy(p => p.LastUsedAt).Take(10).ToListAsync(ct))
        {
            if (await redis.GetDatabase().StringSetAsync($"proxy:lease:{p.Id}", "1", opt.Value.LeaseTtl, When.NotExists))
            {
                await db.Proxies.Where(x => x.Id == p.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastUsedAt, now), ct);
                return p;
            }
        }
        return null;
    }

    public async Task ReportAsync(int proxyId, SessionOutcome outcome, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.Proxies.FirstAsync(x => x.Id == proxyId, ct);
        (p.HealthScore, p.BannedUntil) = ProxyHealth.Apply(p.HealthScore, outcome, DateTimeOffset.UtcNow, opt.Value);
        await db.SaveChangesAsync(ct);
        await redis.GetDatabase().KeyDeleteAsync($"proxy:lease:{proxyId}");
        metrics.ProxyHealth.Record(p.HealthScore, new("proxy", $"{p.Host}:{p.Port}"));
    }
}

public static class ProxyHealth
{
    /// <summary>Regras puras (testáveis): Ok +2 (máx 100); Suspicious −10; NetworkError −15; Blocked −40 e quarentena.</summary>
    public static (int score, DateTimeOffset? bannedUntil) Apply(int score, SessionOutcome o, DateTimeOffset now, ProxyOptions opt) => o switch
    {
        SessionOutcome.Ok           => (Math.Min(100, score + 2), null),
        SessionOutcome.Suspicious   => (Math.Max(0, score - 10), null),
        SessionOutcome.NetworkError => (Math.Max(0, score - 15), null),
        SessionOutcome.Blocked      => (Math.Max(0, score - 40), now.Add(opt.QuarantineAfterBlock)),
        _                           => (score, null),
    };
}
public sealed class ProxyOptions
{
    public const string Section = "Proxies";
    public int MinHealthToLease { get; init; } = 40;
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromMinutes(45);
    public TimeSpan QuarantineAfterBlock { get; init; } = TimeSpan.FromHours(1);
    public string? ImportFile { get; init; }            // ex.: /run/secrets/proxies.json → [{host,port,user,pass,type,country}]
}
```
`ProxyImporter` (hosted service opcional no worker): lê `ImportFile` e faz upsert em `proxy` por `(host, port)`. Credenciais do proxy (`user`/`pass`) **não** existem na entidade do 00-03 — adicionar migration `AddProxyCredentials` com `username` e `password_encrypted` (cifrado com o mesmo `IDataProtector`, propósito `"proxy-credentials"`). A entidade ganha `Username?` e `PasswordEncrypted?`.

Job Hangfire `ProxyHealthDecayJob` (Web, hora em hora): `UPDATE proxy SET health_score = LEAST(100, health_score + 5) WHERE banned_until IS NULL OR banned_until < now()` — recuperação gradual.

### 3. Fingerprints — `Fingerprints/`

```csharp
public sealed record BrowserFingerprint(
    string Id, string UserAgent, int Width, int Height, float DeviceScaleFactor,
    string Platform,            // "Win32" | "MacIntel" | "Linux x86_64"
    int HardwareConcurrency, int DeviceMemory,
    string WebglVendor, string WebglRenderer,
    string[] Languages,         // ["pt-BR","pt","en-US","en"]
    string Locale = "pt-BR", string TimezoneId = "America/Sao_Paulo",
    double Latitude = -27.10, double Longitude = -52.61);

public interface IFingerprintStore
{
    BrowserFingerprint Pick(PlatformCode platform, int? accountId);   // determinístico por conta; aleatório para anônimo
    BrowserFingerprint Get(string id);
}
```
`Fingerprints/profiles.pt-BR.json` (copiado para o output) — perfis **coerentes** (UA ↔ platform ↔ WebGL ↔ viewport):
```json
[
  { "id": "win11-chrome-131-1080p", "userAgent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
    "width": 1920, "height": 1080, "deviceScaleFactor": 1, "platform": "Win32", "hardwareConcurrency": 8, "deviceMemory": 8,
    "webglVendor": "Google Inc. (NVIDIA)", "webglRenderer": "ANGLE (NVIDIA, NVIDIA GeForce GTX 1650 Direct3D11 vs_5_0 ps_5_0, D3D11)",
    "languages": ["pt-BR", "pt", "en-US", "en"] },
  { "id": "win10-chrome-131-1366", "userAgent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
    "width": 1366, "height": 768, "deviceScaleFactor": 1, "platform": "Win32", "hardwareConcurrency": 4, "deviceMemory": 8,
    "webglVendor": "Google Inc. (Intel)", "webglRenderer": "ANGLE (Intel, Intel(R) UHD Graphics 620 Direct3D11 vs_5_0 ps_5_0, D3D11)",
    "languages": ["pt-BR", "pt", "en-US", "en"] },
  { "id": "mac-chrome-131-retina", "userAgent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
    "width": 1440, "height": 900, "deviceScaleFactor": 2, "platform": "MacIntel", "hardwareConcurrency": 8, "deviceMemory": 8,
    "webglVendor": "Google Inc. (Apple)", "webglRenderer": "ANGLE (Apple, Apple M1, OpenGL 4.1)",
    "languages": ["pt-BR", "pt", "en-US", "en"] }
]
```
Regra: a **major version do Chrome no UA deve bater com o Chromium do Playwright 1.49** (Chromium 131). Ao subir o Playwright no CPM, atualizar o JSON (teste `FingerprintProfilesTests.UaMajorMatchesPlaywrightChromium` falha se divergir — lê `browser.Version`).
`Pick`: com `accountId`, `profiles[accountId % profiles.Length]` (a mesma conta sempre com o mesmo "computador"); anônimo → aleatório, mas **fixado por sessão** (gravado em `bot_session.fingerprint`).

### 4. storageState cifrado — `State/`

```csharp
public interface ISessionStateStore
{
    Task<string?> LoadAsync(Guid sessionId, CancellationToken ct);            // JSON em claro do storageState ou null
    Task SaveAsync(Guid sessionId, string storageStateJson, CancellationToken ct);
}

public sealed class DbSessionStateStore(IDbContextFactory<AppDbContext> factory, IDataProtectionProvider dp) : ISessionStateStore
{
    private readonly IDataProtector _protector = dp.CreateProtector("ChinaMarket.BotSession.StorageState.v1");

    public async Task<string?> LoadAsync(Guid sessionId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var enc = await db.BotSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.StorageStateEncrypted).FirstOrDefaultAsync(ct);
        if (enc is null) return null;
        try { return _protector.Unprotect(enc); }
        catch (CryptographicException) { return null; }   // chave rotacionada/perdida → força nova sessão
    }

    public async Task SaveAsync(Guid sessionId, string json, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.BotSessions.Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.StorageStateEncrypted, _protector.Protect(json)), ct);
    }
}
```
**Anel de chaves compartilhado**: Web e Workers registram `services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>()`. `AppDbContext` passa a implementar `IDataProtectionKeyContext` (`DbSet<DataProtectionKey> DataProtectionKeys`) — migration `AddDataProtectionKeys` (agente `dotnet-core-data`, pacote `Microsoft.AspNetCore.DataProtection.EntityFrameworkCore` adicionado ao CPM). Sem isso, o Web não consegue ler o que o worker cifrou (necessário na fase 05 para resolver CAPTCHA via dashboard).

`State/StealthScripts.cs` — init script (string C# `const`, injetado com `AddInitScriptAsync`), parametrizado pelo fingerprint:
```javascript
// {{HW}}, {{MEM}}, {{PLATFORM}}, {{LANGS}}, {{VENDOR}}, {{RENDERER}} substituídos em C#
Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
Object.defineProperty(navigator, 'hardwareConcurrency', { get: () => {{HW}} });
Object.defineProperty(navigator, 'deviceMemory', { get: () => {{MEM}} });
Object.defineProperty(navigator, 'platform', { get: () => '{{PLATFORM}}' });
Object.defineProperty(navigator, 'languages', { get: () => {{LANGS}} });
window.chrome = window.chrome || { runtime: {}, loadTimes() {}, csi() {}, app: {} };
const origQuery = window.navigator.permissions.query.bind(window.navigator.permissions);
window.navigator.permissions.query = (p) => p.name === 'notifications'
  ? Promise.resolve({ state: Notification.permission }) : origQuery(p);
const getParameter = WebGLRenderingContext.prototype.getParameter;
WebGLRenderingContext.prototype.getParameter = function (param) {
  if (param === 37445) return '{{VENDOR}}';   // UNMASKED_VENDOR_WEBGL
  if (param === 37446) return '{{RENDERER}}'; // UNMASKED_RENDERER_WEBGL
  return getParameter.call(this, param);
};
Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3, 4, 5] });
```
Validação: teste `Browser` abre `https://bot.sannysoft.com` (ou a página local `tests/.../Fixtures/stealth-check.html` que reproduz as checagens) e verifica `navigator.webdriver === undefined`, `languages[0] === 'pt-BR'`, `Intl.DateTimeFormat().resolvedOptions().timeZone === 'America/Sao_Paulo'`.

### 5. `PlaywrightSessionFactory` e `SessionManager`

```csharp
public sealed class PlaywrightSessionFactory(IBrowserProvider browsers, ISessionStateStore states, IOptions<BrowserOptions> bo)
{
    public async Task<IBrowserContext> CreateContextAsync(Guid sessionId, BrowserFingerprint fp, Proxy? proxy, string? proxyPassword, CancellationToken ct)
    {
        var state = await states.LoadAsync(sessionId, ct);
        var options = new BrowserNewContextOptions
        {
            UserAgent = fp.UserAgent, ViewportSize = new() { Width = fp.Width, Height = fp.Height }, DeviceScaleFactor = fp.DeviceScaleFactor,
            Locale = fp.Locale, TimezoneId = fp.TimezoneId,
            Geolocation = new() { Latitude = (float)fp.Latitude, Longitude = (float)fp.Longitude }, Permissions = ["geolocation"],
            ExtraHTTPHeaders = new Dictionary<string, string> { ["Accept-Language"] = "pt-BR,pt;q=0.9,en;q=0.8" },
            Proxy = proxy is null ? null : new() { Server = $"http://{proxy.Host}:{proxy.Port}", Username = proxy.Username, Password = proxyPassword },
            StorageState = state,            // JSON em claro, só em memória
            IgnoreHTTPSErrors = false,
        };
        var ctx = await browsers.NewContextAsync(bo.Value.DefaultProfile, options, ct);
        await ctx.AddInitScriptAsync(StealthScripts.Render(fp));
        return ctx;
    }
}

public sealed class SessionManager(IDbContextFactory<AppDbContext> factory, IProxyPool proxies, IFingerprintStore fps, ISessionStateStore states,
    PlaywrightSessionFactory contexts, IDataProtectionProvider dp, IOptions<SessionOptions> opt, ChinaMarketMetrics metrics, ILogger<SessionManager> log) : ISessionManager
{
    public async Task<BotSessionLease> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct)
    {
        var policy = opt.Value.Platforms[platform.ToString()];
        await using var db = await factory.CreateDbContextAsync(ct);
        var platformId = await db.Platforms.Where(p => p.Code == platform).Select(p => p.Id).FirstAsync(ct);

        // 1) conta (opcional para scrape): Active, sem cooldown, menos usada primeiro
        PlatformAccount? account = null;
        if (policy.RequiresAccount || purpose == SessionPurpose.Purchase)
            account = await db.PlatformAccounts.Where(a => a.PlatformId == platformId && a.Status == AccountStatus.Active).OrderBy(a => a.LastLoginOk).FirstOrDefaultAsync(ct)
                      ?? throw new NoAccountAvailableException(platform);

        // 2) sessão reutilizável: Active, não expirada, abaixo do limite, mesma conta (sticky)
        var now = DateTimeOffset.UtcNow;
        var session = await db.BotSessions
            .Where(s => s.Status == SessionStatus.Active && s.ExpiresAt > now && s.RequestsCount < opt.Value.MaxRequestsPerSession
                        && (account == null ? s.PlatformAccountId == null : s.PlatformAccountId == account.Id) && s.Platform == platform)
            .OrderByDescending(s => s.ExpiresAt).FirstOrDefaultAsync(ct);

        Proxy? proxy = null;
        BrowserFingerprint fp;
        if (session is not null && session.ProxyId is not null)
            proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == session.ProxyId && (p.BannedUntil == null || p.BannedUntil < now), ct);

        if (session is null || (policy.RequiresProxy && proxy is null))
        {
            // 3) nova identidade: proxy + fingerprint novos; nunca reaproveitar cookies com outro IP (§5.3)
            proxy = policy.RequiresProxy ? await proxies.LeaseAsync(policy.ProxyCountry, ct) ?? throw new NoProxyAvailableException(platform) : null;
            fp = fps.Pick(platform, account?.Id);
            session = new BotSession { Id = Guid.NewGuid(), Platform = platform, PlatformAccountId = account?.Id, ProxyId = proxy?.Id,
                Fingerprint = JsonSerializer.SerializeToDocument(fp), Status = SessionStatus.Active, RequestsCount = 0, ExpiresAt = now.Add(opt.Value.SessionTtl) };
            db.BotSessions.Add(session); await db.SaveChangesAsync(ct);
        }
        else fp = session.Fingerprint.Deserialize<BrowserFingerprint>()!;

        var proxyPass = proxy?.PasswordEncrypted is null ? null : dp.CreateProtector("proxy-credentials").Unprotect(proxy.PasswordEncrypted);
        var ctx = await contexts.CreateContextAsync(session.Id, fp, proxy, proxyPass, ct);
        metrics.SessionsAcquired.Add(1, new("platform", platform.ToString()), new("reused", (session.RequestsCount > 0).ToString()));
        var lease = new BotSessionLease { SessionId = session.Id, Platform = platform, PlatformAccountId = account?.Id, ProxyId = proxy?.Id, Fingerprint = fp, Context = ctx, RequestsAtAcquire = session.RequestsCount };
        lease.OnDispose = async () => { if (!ctx.Browser?.IsConnected ?? false) return; await ctx.CloseAsync(); };
        return lease;
    }

    public async Task ReleaseAsync(BotSessionLease lease, SessionOutcome outcome, CancellationToken ct)
    {
        try
        {
            if (outcome is SessionOutcome.Ok or SessionOutcome.Suspicious)
                await states.SaveAsync(lease.SessionId, await lease.Context.StorageStateAsync(), ct);   // persiste cookies novos

            await using var db = await factory.CreateDbContextAsync(ct);
            var requests = await CountRequestsAsync(lease);     // contador incrementado por PageVisit via lease (ver nota)
            var newStatus = outcome switch
            {
                SessionOutcome.Blocked or SessionOutcome.SessionExpired => SessionStatus.Expired,
                _ when requests >= opt.Value.MaxRequestsPerSession => SessionStatus.Expired,   // rotação
                _ => SessionStatus.Active,
            };
            await db.BotSessions.Where(s => s.Id == lease.SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RequestsCount, requests).SetProperty(x => x.Status, newStatus), ct);

            if (lease.ProxyId is { } pid) await proxies.ReportAsync(pid, outcome, ct);
            if (lease.PlatformAccountId is { } aid && outcome is SessionOutcome.Blocked)
                await db.PlatformAccounts.Where(a => a.Id == aid).ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, AccountStatus.Locked), ct); // cooldown manual/ job reativa após AccountCooldownAfterBlock
            if (lease.PlatformAccountId is { } aid2 && outcome is SessionOutcome.SessionExpired)
                await db.PlatformAccounts.Where(a => a.Id == aid2).ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, AccountStatus.NeedsLogin), ct);

            metrics.SessionReleases.Add(1, new("platform", lease.Platform.ToString()), new("outcome", outcome.ToString()));
        }
        finally { await lease.Context.CloseAsync(); }
    }
}
```
Nota: `BotSession` precisa de `Platform: PlatformCode` (ou FK para `platform`) para sessões anônimas sem conta — migration `AddPlatformToBotSession`. O contador de requests: `PageVisit` (01-01) recebe o `lease` opcional e incrementa `lease.Requests` (campo `int` com `Interlocked`); `CountRequestsAsync` lê `RequestsAtAcquire + lease.Requests`.

Exceções: `NoProxyAvailableException`, `NoAccountAvailableException` (herdam `ScrapeInfrastructureException`) — o worker (01-05) marca o run como `Failed` com `error` claro e **não** faz retry imediato.

### 6. Registro — `AddChinaMarketSessions`

```csharp
public static IServiceCollection AddChinaMarketSessions(this IServiceCollection s, IConfiguration cfg)
{
    s.Configure<SessionOptions>(cfg.GetSection(SessionOptions.Section));
    s.Configure<ProxyOptions>(cfg.GetSection(ProxyOptions.Section));
    s.AddSingleton<IProxyPool, DbProxyPool>();
    s.AddSingleton<IFingerprintStore>(_ => new JsonFingerprintStore(Path.Combine(AppContext.BaseDirectory, "Fingerprints", "profiles.pt-BR.json")));
    s.AddSingleton<ISessionStateStore, DbSessionStateStore>();
    s.AddSingleton<PlaywrightSessionFactory>();
    s.AddSingleton<ISessionManager, SessionManager>();
    s.AddHostedService<ProxyImporter>();
    return s;
}
```
Pré-requisito no `Program.cs`: `builder.Services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>();`.

## Critérios de aceite (Given/When/Then)

1. **Given** política Rakumart (`RequiresProxy=false`), **When** `AcquireAsync(Rakumart, Scrape)`, **Then** lease sem `ProxyId`, context com `Locale=pt-BR`, `TimezoneId=America/Sao_Paulo`, e `bot_session` criada com `fingerprint` JSON e `status=Active`.
2. **Given** política AliExpress e 2 proxies BR (`health 90` e `health 60`) + 1 US, **When** `AcquireAsync(AliExpress, Scrape)`, **Then** escolhe o BR de `health 90`; `proxy.last_used_at` atualizado; chave Redis `proxy:lease:{id}` existe.
3. **Given** o mesmo proxy já emprestado (chave Redis presente), **When** segundo worker chama `AcquireAsync`, **Then** recebe o proxy de `health 60` (nunca o mesmo IP em duas identidades).
4. **Given** lease liberado com `Ok`, **When** nova `AcquireAsync` para a mesma plataforma/conta, **Then** reutiliza a mesma `bot_session` (mesmo `SessionId`, mesmo proxy, mesmo fingerprint) e o context carrega os cookies salvos (`context.CookiesAsync()` contém cookie gravado no run anterior).
5. **Given** `storage_state_encrypted` no banco, **When** lido via SQL, **Then** não é JSON legível (começa com prefixo Data Protection `CfDJ8`); `Unprotect` devolve JSON válido.
6. **Given** release com `Blocked`, **Then** `proxy.health_score` cai 40 e `banned_until ≈ now+1h`; `bot_session.status=Expired`; conta (se houver) `Locked`.
7. **Given** `requests_count` ≥ `MaxRequestsPerSession`, **When** release `Ok`, **Then** sessão vira `Expired` e o próximo acquire cria identidade nova.
8. **Given** context criado, **When** avalia `navigator.webdriver`, `navigator.languages[0]`, `Intl.DateTimeFormat().resolvedOptions().timeZone`, WebGL `UNMASKED_RENDERER`, **Then** `undefined`, `pt-BR`, `America/Sao_Paulo`, renderer do perfil.
9. **Given** nenhum proxy BR saudável, **When** `AcquireAsync(AliExpress, Scrape)`, **Then** `NoProxyAvailableException` em < 1 s (sem abrir browser).

## Testes

`tests/ChinaMarket.ScraperTests/Sessions/` (`[Trait("Category","Sessions")]`, Testcontainers Postgres + Redis; browser só onde indicado):

- `ProxyHealthTests` ([Theory] puro): tabela de `Apply`.
- `DbProxyPoolTests`: cenários 2, 3, 9; `Report_Blocked_quarentena`; `Decay_job_recupera_5_por_hora`.
- `DbSessionStateStoreTests`: round-trip protect/unprotect; chave diferente → `LoadAsync` retorna `null` (não lança).
- `SessionManagerTests` (com `IBrowserProvider` fake que devolve `IBrowserContext` NSubstitute): cenários 1, 4, 6, 7; `Nunca_mistura_cookies_com_proxy_novo` (sessão com proxy banido → nova sessão sem `StorageState`).
- `StealthScriptsTests` (`Category=Browser`, Chromium real): cenário 8 contra `Fixtures/stealth-check.html`.
- `FingerprintProfilesTests`: todos os perfis têm campos coerentes (UA contém `Windows` ⇔ `platform=Win32`); major do Chrome == major do Chromium do Playwright.

## Definition of Done (checklist)

- [ ] `ISessionManager`/`SessionManager`/`BotSessionLease`/`SessionPurpose`/`SessionOutcome` em `Sessions/`
- [ ] `IProxyPool`/`DbProxyPool`/`ProxyHealth`/`ProxyImporter`; migration `AddProxyCredentials` (username, password_encrypted)
- [ ] `IFingerprintStore` + `profiles.pt-BR.json` (≥ 12 perfis coerentes) copiado para o output
- [ ] `ISessionStateStore` com `IDataProtector`; Data Protection com chaves no Postgres (migration `AddDataProtectionKeys`, Web e Workers com `SetApplicationName("ChinaMarket")`)
- [ ] Migration `AddPlatformToBotSession`
- [ ] `StealthScripts` parametrizado e validado em Chromium real
- [ ] `PlaywrightSessionFactory` conforme §5.3; `AddChinaMarketSessions` registrado
- [ ] Job `ProxyHealthDecayJob` registrado no `HangfireJobsRegistrar` (00-08)
- [ ] Métricas `SessionsAcquired`, `SessionReleases`, `ProxyHealth` adicionadas em `ChinaMarketMetrics` (00-07)
- [ ] Testes `Category=Sessions` e `Category=Browser` verdes; `grep -rn "StorageStateEncrypted" src/ | grep -v Protect` não mostra gravação em claro

## Riscos e observações

- **Rakumart sem proxy** usa o IP do servidor (VPS). Se o site bloquear datacenter, trocar a política para `RequiresProxy=true, ProxyCountry="BR"` em `appsettings` — sem código. §5.2 sugere também negociar API/planilha oficial.
- **Proxies residenciais "rotating" por requisição** quebram o sticky; contratar plano com *sticky session ≥ 30 min* (porta/sessão fixa) — documentar no README de infra.
- **Rotação de chaves do Data Protection** (90 dias por padrão) não invalida dados antigos (chaves antigas ficam no anel), mas perder a tabela = perder todas as sessões (apenas força novos logins; nada irrecuperável).
- **Detecção de headless via WebGL/Canvas** evolui; o stealth aqui é o mínimo. Se a taxa de `Captcha` subir, a fase 06 avalia `playwright-extra`-like patches adicionais ou browser persistente (`LaunchPersistentContextAsync`) por conta.
- **`ExecuteUpdateAsync` com enum string**: o EF traduz `SetProperty(x => x.Status, SessionStatus.Expired)` usando o conversor configurado — validar no teste de integração (há casos em que é preciso `.HasConversion<string>()` também no parâmetro).

# 02-03 — Shopee: scraper com sessão logada e interceptação de XHR

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | playwright-scraper |
| Depende de | 01-01 (Scraping.Core), 01-02 (SessionManager, storageState criptografado, proxy pool), 01-07 (fixtures), 02-01 (DTOs `MarketplaceListingDto`/`SellerDto`) |
| Estimativa | 4d |
| Status | todo |

## Objetivo

Implementar `ShopeeScraper` em `src/ChinaMarket.Scraping.Core/Marketplaces/Shopee/` que, usando **sessão logada persistente** em conta dedicada, navega na busca da Shopee Brasil e **intercepta as respostas JSON** de `/api/v4/search/search_items` e `/api/v4/item/get`, em vez de ler o DOM. Deve respeitar ≤ 300 páginas/dia/conta, rodar com `--headless=new`, detectar challenge/captcha e produzir `MarketplaceListingDto`/`SellerDto`.

## Contexto

- `docs/arquitetura.md` §5.2 (Shopee): "Muito alta (anti-bot proprietário, JS challenge, exige login para muitos dados). Playwright headed-like (`--headless=new`), proxy residencial BR, sessões logadas persistentes, volume baixo (≤ 300 páginas/dia/conta). Interceptar respostas XHR (`/api/v4/search/search_items`) em vez de parsear DOM".
- §5.1 L4: "storageState por conta/plataforma, criptografado no DB; rotação de conta quando `requests_count` > limite; detecção de bloqueio: 403 · 429 · captcha · redirect login · DOM vazio".
- §5.3: "Uma identidade = (conta, fingerprint, proxy sticky, storageState); nunca misturar".
- §2.2 `bot_session.requests_count`, `platform_account`.

## Escopo

**Dentro**
- `IShopeeScraper.SearchAsync(query, maxPages)` e `GetItemAsync(shopId, itemId)`.
- `ShopeeJsonParser` (System.Text.Json) para os payloads v4: preço (`price` em centavos ×10⁵ → BRL), `historical_sold`/`sold`, `item_rating.rating_star`, `shop_location`, `shopid`, `itemid`, `name`, `image`.
- Contador diário de páginas por conta em Redis (`shopee:pages:{accountId}:{yyyyMMdd}`, TTL 48 h).
- `ShopeeChallengeDetector` (redirect para `/verify/`, `/buyer/login`, título "Verificação", resposta `error: 90309999`, 403).
- Login assistido inicial (1 vez por conta, headed, operador digita credenciais/OTP; o scraper só persiste o `storageState`).
- `shopee.selectors.json` mínimo (apenas o necessário para disparar a busca e paginar).

**Fora**
- Criação de contas, solver de captcha automático (06-Hardening), Shopee Affiliate/Open Platform API (avaliar depois), compra.

## Tarefas

### 1. Opções

```csharp
public sealed class ShopeeOptions
{
    public const string Section = "Shopee";
    public string BaseUrl { get; init; } = "https://shopee.com.br";
    public int MaxPagesPerDayPerAccount { get; init; } = 300;
    public int MaxPagesPerQuery { get; init; } = 3;               // 60 itens/página na v4
    public int MinDelayMs { get; init; } = 2500;
    public int MaxDelayMs { get; init; } = 7000;
    public bool HeadlessNew { get; init; } = true;
    public string[] SearchApiPatterns { get; init; } = ["**/api/v4/search/search_items*"];
    public string[] ItemApiPatterns  { get; init; } = ["**/api/v4/item/get*", "**/api/v4/pdp/get_pc*"];
}
```
Registro: `services.AddShopeeScraper()` → `IShopeeScraper`, `ShopeeJsonParser`, `ShopeeDailyQuota`, `ShopeeChallengeDetector`.

### 2. Lançamento do browser (headless=new)

Em `IBrowserProvider` (01-01) adicionar suporte a `BrowserLaunchProfile.HeadlessNew`:
```csharp
await playwright.Chromium.LaunchAsync(new()
{
    Headless = false,                                   // "new headless" é passado por arg
    Args = ["--headless=new", "--disable-blink-features=AutomationControlled", "--lang=pt-BR", "--window-size=1366,768"],
    Channel = "chrome"                                 // Chrome real, não Chromium — fingerprint mais crível
});
```
`PlaywrightSessionFactory.CreateContextAsync` (§5.3) já aplica locale/timezone/geolocation/proxy/`StealthScripts.Default`; para Shopee acrescentar `ViewportSize` do fingerprint e `DeviceScaleFactor = 1`.

### 3. Quota diária

`Marketplaces/Shopee/ShopeeDailyQuota.cs`
```csharp
public sealed class ShopeeDailyQuota(IConnectionMultiplexer redis, IOptions<ShopeeOptions> opt, TimeProvider clock)
{
    public async Task<bool> TryConsumeAsync(int accountId, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var key = $"shopee:pages:{accountId}:{clock.GetUtcNow().ToOffset(TimeSpan.FromHours(-3)):yyyyMMdd}";
        var n = await db.StringIncrementAsync(key);
        if (n == 1) await db.KeyExpireAsync(key, TimeSpan.FromHours(48));
        if (n <= opt.Value.MaxPagesPerDayPerAccount) return true;
        await db.StringDecrementAsync(key);
        return false;
    }
}
```
Quando `false`, o scraper lança `QuotaExceededException(PlatformCode.Shopee, accountId)`; o `SessionManager` tenta outra conta (`AcquireAsync` com `exclude: accountId`); se nenhuma, o run termina com `status = PartialQuota`.

### 4. Detector de challenge

```csharp
public sealed class ShopeeChallengeDetector
{
    private static readonly string[] ChallengePaths = ["/verify/", "/buyer/login", "/captcha", "/anti-bot"];
    public BlockSignal Inspect(IPage page, IResponse? resp, JsonDocument? api)
    {
        if (resp?.Status is 403 or 429) return BlockSignal.HardBlock;
        if (ChallengePaths.Any(p => page.Url.Contains(p, StringComparison.OrdinalIgnoreCase))) return BlockSignal.Captcha;
        if (api?.RootElement.TryGetProperty("error", out var e) == true && e.ValueKind == JsonValueKind.Number && e.GetInt32() != 0)
            return e.GetInt32() == 90309999 ? BlockSignal.Captcha : BlockSignal.SuspiciousEmpty;
        return BlockSignal.None;
    }
}
```
`BlockSignal.Captcha` em Shopee → sessão liberada com `Blocked`, conta entra em cooldown de 6 h (`bot_session.status = cooldown`, `expires_at`), proxy perde health. Não tentar resolver automaticamente nesta fase.

### 5. Scraper com interceptação

`Marketplaces/Shopee/ShopeeScraper.cs`
```csharp
public sealed class ShopeeScraper(ISessionManager sessions, IBrowserProvider browsers, DomainThrottle throttle,
    ShopeeDailyQuota quota, ShopeeChallengeDetector challenge, ShopeeJsonParser parser,
    ShopeeSelectors sel, IOptions<ShopeeOptions> opt, ILogger<ShopeeScraper> log) : IShopeeScraper
{
    private const string Domain = "shopee.com.br";

    public async Task<IReadOnlyList<MarketplaceListingDto>> SearchAsync(string query, CancellationToken ct)
    {
        var session = await sessions.AcquireAsync(PlatformCode.Shopee, SessionPurpose.Scrape, ct);
        var outcome = SessionOutcome.Ok;
        var results = new List<MarketplaceListingDto>();
        try
        {
            await using var context = await browsers.CreateContextAsync(session, BrowserLaunchProfile.HeadlessNew, ct);
            var page = await context.NewPageAsync();
            await page.RouteAsync("**/*.{png,jpg,jpeg,webp,gif,mp4}", r => r.AbortAsync());

            // navegação orgânica: home → campo de busca → Enter (§5.1 C4)
            await throttle.WaitAsync(Domain, ct);
            await page.GotoAsync(opt.Value.BaseUrl, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
            await EnsureLoggedInAsync(page, session, ct);
            await page.GetByRole(AriaRole.Searchbox).First.FillAsync(query, new() { Timeout = 15_000 });

            for (var p = 0; p < opt.Value.MaxPagesPerQuery; p++)
            {
                if (!await quota.TryConsumeAsync(session.PlatformAccountId, ct)) throw new QuotaExceededException(PlatformCode.Shopee, session.PlatformAccountId);
                await throttle.WaitAsync(Domain, ct);
                await HumanDelay.Random(opt.Value.MinDelayMs, opt.Value.MaxDelayMs, ct);

                var waitSearch = page.WaitForResponseAsync(r => opt.Value.SearchApiPatterns.Any(g => Glob.IsMatch(r.Url, g)) && r.Status == 200,
                                                           new() { Timeout = 30_000 });
                if (p == 0) await page.Keyboard.PressAsync("Enter");
                else await page.Locator(sel.Search.NextPage).ClickAsync();

                var apiResp = await waitSearch;
                using var json = JsonDocument.Parse(await apiResp.BodyAsync());
                var signal = challenge.Inspect(page, apiResp, json);
                if (signal is BlockSignal.HardBlock or BlockSignal.Captcha) { outcome = SessionOutcome.Blocked; throw new BlockedException(Domain, signal); }

                var items = parser.ParseSearch(json, opt.Value.BaseUrl);
                if (items.Count == 0) break;
                results.AddRange(items);
                await page.Mouse.WheelAsync(0, Random.Shared.Next(800, 2000));
            }
            await sessions.PersistStateAsync(session, await context.StorageStateAsync(), ct); // cookies renovados, criptografados
            return results;
        }
        finally { await sessions.ReleaseAsync(session, outcome, ct); }
    }

    private async Task EnsureLoggedInAsync(IPage page, BotSession s, CancellationToken ct)
    {
        var loggedIn = await page.Locator(sel.Header.AvatarOrUsername).IsVisibleAsync(new() { Timeout = 8000 });
        if (loggedIn) return;
        throw new SessionExpiredException(PlatformCode.Shopee, s.PlatformAccountId,
            "Sessão Shopee expirada. Rode `chinamarket shopee-login --account {id}` (headed) para renovar o storageState.");
    }
}
```

### 6. Parser JSON

`Marketplaces/Shopee/ShopeeJsonParser.cs` — campos v4 (confirmar na fixture; a Shopee renomeia campos com frequência):
```csharp
public IReadOnlyList<MarketplaceListingDto> ParseSearch(JsonDocument doc, string baseUrl)
{
    if (!doc.RootElement.TryGetProperty("items", out var items)) return [];
    var now = DateTimeOffset.UtcNow; var list = new List<MarketplaceListingDto>();
    foreach (var wrap in items.EnumerateArray())
    {
        var b = wrap.TryGetProperty("item_basic", out var ib) ? ib : wrap;
        long shopId = b.GetProperty("shopid").GetInt64(), itemId = b.GetProperty("itemid").GetInt64();
        var price = b.GetProperty("price").GetInt64() / 100_000m;              // 12990000 → 129.90
        var sold = b.TryGetProperty("historical_sold", out var hs) ? hs.GetInt32() : b.TryGetProperty("sold", out var sd) ? sd.GetInt32() : (int?)null;
        var rating = b.TryGetProperty("item_rating", out var ir) && ir.TryGetProperty("rating_star", out var rs) ? Math.Round(rs.GetDecimal(), 2) : (decimal?)null;
        var name = b.GetProperty("name").GetString() ?? "";
        var slug = Regex.Replace(name, @"[^\w]+", "-").Trim('-');
        list.Add(new(PlatformCode.Shopee, $"{shopId}.{itemId}", $"{baseUrl}/{slug}-i.{shopId}.{itemId}", name, price, sold, rating,
            FreeShipping: b.TryGetProperty("show_free_shipping", out var fs) && fs.GetBoolean(), ListingType: null,
            ImageUrl: b.TryGetProperty("image", out var img) ? $"https://down-br.img.susercontent.com/file/{img.GetString()}" : null,
            SellerExternalId: shopId.ToString(), Attributes: new Dictionary<string, string> { ["shop_location"] = b.TryGetProperty("shop_location", out var loc) ? loc.GetString() ?? "" : "" },
            CapturedAt: now));
    }
    return list;
}
```
`ParseItem(JsonDocument)` → `(MarketplaceListingDto, SellerDto)` a partir de `data.item` / `data.shop_detailed` (`rating_star`, `rating_count`, `item_count`, `name`).

### 7. Login assistido (ferramenta de operador)

`src/ChinaMarket.Worker.Marketplace/Tools/ShopeeLoginCommand.cs` (System.CommandLine, `dotnet run -- shopee-login --account 2`): abre Chrome headed com o proxy sticky da conta, navega para `/buyer/login`, espera o operador concluir (incluindo OTP por SMS) até `AvatarOrUsername` ficar visível, então chama `sessions.PersistStateAsync` (storageState criptografado) e registra `platform_account.last_login_ok`. Nunca lê/armazena a senha.

### 8. Fixtures

`tests/ChinaMarket.ScraperTests/Fixtures/shopee/`: `search_items_fone-tws.json`, `search_items_empty.json`, `search_items_error_90309999.json`, `item_get.json`, `pdp_get_pc.json`. Gravar via `apiResp.BodyAsync()` no smoke, remover cabeçalhos/cookies.

## Critérios de aceite

- **Given** conta com `storageState` válido **When** `SearchAsync("capinha iphone 15")` **Then** retorna até 180 itens em ≤ 3 respostas interceptadas de `search_items`, nenhum seletor de card de produto é usado.
- **Given** contador Redis da conta = 300 hoje **When** nova página **Then** `QuotaExceededException` e nenhuma navegação extra.
- **Given** API responde `{"error":90309999}` ou URL vai para `/verify/` **Then** `BlockedException(Captcha)`, sessão `Blocked`, conta em cooldown 6 h.
- **Given** header sem avatar após carregar home **Then** `SessionExpiredException` com instrução do comando de login; run marcado `Failed` com mensagem legível.
- **Given** `price = 12990000` **Then** `PriceBrl = 129.90m`; `historical_sold = 1532` → `SoldCount = 1532`; `ExternalId = "{shopid}.{itemid}"`.
- **Given** browser lançado **Then** args contêm `--headless=new` e `navigator.webdriver === undefined` (verificado em smoke com `page.EvaluateAsync`).

## Testes

- `ShopeeJsonParserTests` (fixtures): `ParseSearch_MapsPriceAndSold`, `ParseSearch_EmptyItems`, `ParseItem_MapsShopRating`, `ParseSearch_ToleratesMissingOptionalFields`.
- `ShopeeDailyQuotaTests` com `Testcontainers.Redis`: `AllowsUpTo300`, `RejectsThe301st`, `KeyUsesBrtDate`.
- `ShopeeChallengeDetectorTests`: 403, `/verify/`, erro 90309999, ok.
- `ShopeeScraperTests` com `IBrowserProvider` fake e `page.RouteAsync("**/api/v4/search/search_items*", r => r.FulfillAsync(json))`: `InterceptsSearchResponse`, `StopsOnQuota`, `BlockedReleasesSession`.
- `[Trait("Category","Smoke")] Shopee_RealSearch` com `SCRAPER_SMOKE=1` e conta configurada.

## Definition of Done

- [ ] `ShopeeOptions`, quota, detector, parser, scraper, comando de login implementados e registrados.
- [ ] `shopee.selectors.json` contém apenas `search.nextPage`, `header.avatarOrUsername`, `login.*`; nenhum seletor em C#.
- [ ] `SessionManager` recusa proxies datacenter e contas em cooldown para `PlatformCode.Shopee`.
- [ ] Fixtures JSON reais (anonimizadas) e testes offline verdes.
- [ ] Procedimento de login assistido documentado no README do worker (conta dedicada, nunca conta pessoal — §5.4).
- [ ] `dotnet test tests/ChinaMarket.ScraperTests --filter Category!=Smoke` verde.

## Riscos e observações

- Shopee altera nomes de endpoint/campos (`search_items` ↔ `search_items_v2`, `pdp/get_pc`); `SearchApiPatterns` é configurável para reagir sem deploy.
- Sessões expiram em ~7–30 dias; prever job Hangfire semanal que faz um acesso leve à home para renovar cookies (consome 1 página da quota).
- Risco de banimento da conta dedicada: manter 2–3 contas, cada uma com proxy sticky próprio; nunca compartilhar proxy entre contas.
- Preço promocional: `price` pode ser mínimo da faixa (`price_min`/`price_max`); registrar `price_min` em `attributes` para o MarginCalculator conservador.

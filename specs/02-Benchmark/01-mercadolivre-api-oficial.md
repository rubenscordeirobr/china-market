# 02-01 — Mercado Livre: cliente da API oficial (`MercadoLivreApiClient`)

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | playwright-scraper |
| Depende de | 00-03 (entidades/AppDbContext), 00-04 (MassTransit), 00-07 (Redis/IFxRateProvider base), 01-01 (Scraping.Core), 01-02 (SessionManager/IDataProtector) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Implementar em `src/ChinaMarket.Scraping.Core/Marketplaces/MercadoLivre/` um cliente tipado da **API oficial do Mercado Livre** (OAuth 2.0, site `MLB`) que busca anúncios por palavra-chave, enriquece cada item com detalhes e reputação do vendedor, respeita o rate limit e devolve DTOs prontos para o upsert em `marketplace_listing` e `seller`. Esta é a fonte primária de benchmark do ML; o scraper Playwright (02-02) é só fallback.

## Contexto

- `docs/arquitetura.md` §5.2: "Preferir a API oficial (`/sites/MLB/search`, `/items/{id}`) com OAuth — é legítima, gratuita e retorna `sold_quantity` e reputação".
- §5.4 (conformidade) e §10 ADR #5: API oficial por estabilidade e legalidade.
- §2.2: tabelas `marketplace_listing` (`UNIQUE (platform_id, external_id)`) e `seller`.
- §1.2: `ChinaMarket.Scraping.Core` abriga abstrações e parsers; `Worker.Marketplace` consome.

**Endpoints (confirmar em https://developers.mercadolivre.com.br/pt_br/ — a API muda com frequência; em 2024/2025 vários endpoints passaram a exigir token e alguns campos foram removidos da busca pública):**

| Uso | Endpoint | Observação |
|---|---|---|
| Token | `POST https://api.mercadolibre.com/oauth/token` | `grant_type=authorization_code` (1ª vez) e `refresh_token` (renovação). Refresh token é de uso único: cada renovação devolve um novo. Doc: "Autenticação e Autorização" |
| Busca | `GET https://api.mercadolibre.com/sites/MLB/search?q={q}&limit=50&offset={n}` | Exige `Authorization: Bearer`. Máx. `limit=50`; `offset` ≤ 1000 sem escopo especial. Campos: `id, title, price, sold_quantity*, seller.id, shipping.free_shipping, listing_type_id, thumbnail, permalink, condition` (*`sold_quantity` pode não ser retornado na busca — verificar; se ausente, usar 02-02) |
| Item | `GET https://api.mercadolibre.com/items/{id}?attributes=id,title,price,sold_quantity,listing_type_id,shipping,seller_id,thumbnail,permalink,status,attributes` | Suporta multiget: `/items?ids=MLB1,MLB2` (≤ 20 ids) |
| Vendedor | `GET https://api.mercadolibre.com/users/{id}` | `nickname, seller_reputation.level_id, seller_reputation.transactions.completed, seller_reputation.transactions.ratings.positive` |
| Visitas (opcional) | `GET https://api.mercadolibre.com/items/{id}/visits/time_window?last=30&unit=day` | Útil como proxy de demanda quando `sold_quantity` é omitido |

## Escopo

**Dentro**
- App registrada no DevCenter (documentar no README do worker: redirect URI, escopos `read`, `offline_access`).
- `MercadoLivreTokenStore`: refresh token/access token persistidos em `platform_account` (`secret_ref` → coluna `oauth_tokens_encrypted JSONB`) criptografados com `IDataProtector`.
- `MercadoLivreApiClient` (typed `HttpClient` + Polly) com `SearchAsync`, `GetItemsAsync`, `GetSellerAsync`, `GetVisitsAsync`.
- Rate limiter local (`≤ 5 req/s` burst, configurável) + tratamento de `429` com `Retry-After`.
- Mapper para `MarketplaceListingDto` / `SellerDto` (records em `Scraping.Core/Marketplaces/Contracts/`).
- Testes offline com fixtures JSON.

**Fora**
- Persistência no banco (02-04), scraping DOM (02-02), publicação de anúncios/vendas via API, webhooks de notificação do ML.

## Tarefas

### 1. Opções e registro

`src/ChinaMarket.Scraping.Core/Marketplaces/MercadoLivre/MercadoLivreOptions.cs`
```csharp
public sealed class MercadoLivreOptions
{
    public const string Section = "MercadoLivre";
    public string BaseUrl { get; init; } = "https://api.mercadolibre.com/";
    public string ClientId { get; init; } = default!;          // user-secrets / env ML__CLIENTID
    public string ClientSecret { get; init; } = default!;      // nunca em appsettings.json
    public string RedirectUri { get; init; } = default!;
    public int SearchPageSize { get; init; } = 50;
    public int MaxPagesPerQuery { get; init; } = 3;            // 150 anúncios por query
    public int RequestsPerSecond { get; init; } = 5;
    public bool FetchVisits { get; init; } = false;
    public bool UseScraperFallback { get; init; } = false;     // ver 02-02
}
```

`src/ChinaMarket.Scraping.Core/DependencyInjection.cs` (método `AddMercadoLivreApi`):
```csharp
services.AddOptions<MercadoLivreOptions>().BindConfiguration(MercadoLivreOptions.Section)
        .Validate(o => !string.IsNullOrWhiteSpace(o.ClientId), "MercadoLivre:ClientId obrigatório");
services.AddSingleton<MercadoLivreRateLimiter>();
services.AddScoped<IMercadoLivreTokenStore, MercadoLivreTokenStore>();
services.AddTransient<MercadoLivreAuthHandler>();
services.AddHttpClient<IMercadoLivreApiClient, MercadoLivreApiClient>((sp, http) =>
    {
        http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<MercadoLivreOptions>>().Value.BaseUrl);
        http.DefaultRequestHeaders.Accept.Add(new("application/json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ChinaMarket/1.0 (+internal)");
        http.Timeout = TimeSpan.FromSeconds(30);
    })
    .AddHttpMessageHandler<MercadoLivreAuthHandler>()
    .AddStandardResilienceHandler(o =>               // Microsoft.Extensions.Http.Resilience (Polly v8)
    {
        o.Retry.MaxRetryAttempts = 3;
        o.Retry.BackoffType = DelayBackoffType.Exponential;
        o.Retry.UseJitter = true;
        o.Retry.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway
            || args.Outcome.Exception is HttpRequestException or TimeoutRejectedException);
        o.Retry.DelayGenerator = args =>               // honra Retry-After
        {
            var ra = args.Outcome.Result?.Headers.RetryAfter?.Delta;
            return ValueTask.FromResult<TimeSpan?>(ra);
        };
        o.CircuitBreaker.FailureRatio = 0.5;
        o.CircuitBreaker.MinimumThroughput = 10;
        o.CircuitBreaker.BreakDuration = TimeSpan.FromMinutes(2);
        o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
    });
```

### 2. Token store criptografado e handler OAuth

`Marketplaces/MercadoLivre/Auth/OAuthTokens.cs`
```csharp
public sealed record OAuthTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt, long UserId)
{
    public bool IsExpiringSoon(TimeProvider clock) => ExpiresAt - clock.GetUtcNow() < TimeSpan.FromMinutes(5);
}
```

`Marketplaces/MercadoLivre/Auth/MercadoLivreTokenStore.cs` — grava em `platform_account` do platform `MERCADOLIVRE` (criar migration `AddOAuthTokensToPlatformAccount` no Core adicionando `oauth_tokens_encrypted TEXT NULL`):
```csharp
public interface IMercadoLivreTokenStore
{
    Task<OAuthTokens?> GetAsync(CancellationToken ct);
    Task SaveAsync(OAuthTokens tokens, CancellationToken ct);
}

public sealed class MercadoLivreTokenStore(IDbContextFactory<AppDbContext> factory,
                                           IDataProtectionProvider dp) : IMercadoLivreTokenStore
{
    private readonly IDataProtector _protector = dp.CreateProtector("ChinaMarket.MercadoLivre.OAuth.v1");

    public async Task<OAuthTokens?> GetAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var enc = await db.PlatformAccounts.AsNoTracking()
            .Where(a => a.Platform.Code == PlatformCode.MercadoLivre && a.Status == "active")
            .Select(a => a.OAuthTokensEncrypted).FirstOrDefaultAsync(ct);
        return enc is null ? null : JsonSerializer.Deserialize<OAuthTokens>(_protector.Unprotect(enc));
    }

    public async Task SaveAsync(OAuthTokens tokens, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var acc = await db.PlatformAccounts.FirstAsync(a => a.Platform.Code == PlatformCode.MercadoLivre, ct);
        acc.OAuthTokensEncrypted = _protector.Protect(JsonSerializer.Serialize(tokens));
        acc.LastLoginOk = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
```

`Marketplaces/MercadoLivre/Auth/MercadoLivreAuthHandler.cs` — `DelegatingHandler` que injeta o bearer e renova com lock (um refresh por processo; o refresh token é de uso único):
```csharp
public sealed class MercadoLivreAuthHandler(IMercadoLivreTokenStore store, IOptions<MercadoLivreOptions> opt,
                                            IHttpClientFactory httpFactory, TimeProvider clock,
                                            ILogger<MercadoLivreAuthHandler> log) : DelegatingHandler
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var tokens = await store.GetAsync(ct) ?? throw new MercadoLivreNotAuthorizedException(
            "Nenhum token ML. Execute o fluxo de autorização (ver README: /ml/oauth/callback).");
        if (tokens.IsExpiringSoon(clock)) tokens = await RefreshAsync(tokens, ct);

        req.Headers.Authorization = new("Bearer", tokens.AccessToken);
        var resp = await base.SendAsync(req, ct);
        if (resp.StatusCode != HttpStatusCode.Unauthorized) return resp;

        log.LogWarning("ML 401 — forçando refresh");
        tokens = await RefreshAsync(tokens, ct);
        req.Headers.Authorization = new("Bearer", tokens.AccessToken);
        return await base.SendAsync(req, ct);              // 2ª falha propaga 401 → worker marca run como Failed
    }

    private async Task<OAuthTokens> RefreshAsync(OAuthTokens current, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var latest = await store.GetAsync(ct);
            if (latest is not null && !latest.IsExpiringSoon(clock) && latest.AccessToken != current.AccessToken)
                return latest;                                  // outro fluxo já renovou
            var http = httpFactory.CreateClient("ml-oauth");    // client sem o handler (evita recursão)
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = opt.Value.ClientId,
                ["client_secret"] = opt.Value.ClientSecret, ["refresh_token"] = current.RefreshToken
            });
            using var resp = await http.PostAsync($"{opt.Value.BaseUrl}oauth/token", content, ct);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct) ?? throw new InvalidOperationException("token vazio");
            var fresh = new OAuthTokens(body.access_token, body.refresh_token,
                                        clock.GetUtcNow().AddSeconds(body.expires_in), body.user_id);
            await store.SaveAsync(fresh, ct);
            return fresh;
        }
        finally { Gate.Release(); }
    }

    private sealed record TokenResponse(string access_token, string refresh_token, int expires_in, long user_id);
}
```

Fluxo inicial (uma vez, manual): página mínima `Components/Pages/Ops/MlOAuth.razor` no Web (`[Authorize(Roles="Admin")]`) que mostra a URL `https://auth.mercadolivre.com.br/authorization?response_type=code&client_id={id}&redirect_uri={uri}` e um `MudTextField` para colar o `code`; o serviço troca por tokens (`grant_type=authorization_code`) e chama `SaveAsync`. Sem endpoint REST — o redirect pode apontar para uma URL estática qualquer; o `code` é copiado da barra de endereço.

### 3. Rate limiter

`Marketplaces/MercadoLivre/MercadoLivreRateLimiter.cs` — `System.Threading.RateLimiting.TokenBucketRateLimiter` (`TokenLimit = rps`, `ReplenishmentPeriod = 1s`, `TokensPerPeriod = rps`, `QueueLimit = 100`). Chamado no início de cada método do client com `await using var lease = await limiter.AcquireAsync(1, ct)`.

### 4. Client e DTOs

`Marketplaces/Contracts/MarketplaceListingDto.cs`
```csharp
public sealed record MarketplaceListingDto(
    PlatformCode Platform, string ExternalId, string Url, string TitleRaw, decimal PriceBrl,
    int? SoldCount, decimal? Rating, bool FreeShipping, string? ListingType, string? ImageUrl,
    string SellerExternalId, IReadOnlyDictionary<string, string> Attributes, DateTimeOffset CapturedAt);

public sealed record SellerDto(PlatformCode Platform, string ExternalId, string? Name,
    decimal? Rating, int ReviewsCount, int SalesCount, string? LevelId);
```

`Marketplaces/MercadoLivre/MercadoLivreApiClient.cs`
```csharp
public interface IMercadoLivreApiClient
{
    IAsyncEnumerable<MlSearchItem> SearchAsync(string query, CancellationToken ct);
    Task<IReadOnlyList<MlItem>> GetItemsAsync(IEnumerable<string> ids, CancellationToken ct);   // multiget ≤ 20
    Task<MlUser?> GetSellerAsync(long sellerId, CancellationToken ct);
    Task<int?> GetVisitsLast30dAsync(string itemId, CancellationToken ct);
}

public sealed class MercadoLivreApiClient(HttpClient http, MercadoLivreRateLimiter limiter,
                                          IOptions<MercadoLivreOptions> opt) : IMercadoLivreApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async IAsyncEnumerable<MlSearchItem> SearchAsync(string query, [EnumeratorCancellation] CancellationToken ct)
    {
        var o = opt.Value;
        for (var page = 0; page < o.MaxPagesPerQuery; page++)
        {
            await using var lease = await limiter.AcquireAsync(ct);
            var url = $"sites/MLB/search?q={Uri.EscapeDataString(query)}&limit={o.SearchPageSize}&offset={page * o.SearchPageSize}";
            var result = await http.GetFromJsonAsync<MlSearchResponse>(url, Json, ct);
            if (result is null || result.Results.Count == 0) yield break;
            foreach (var r in result.Results) yield return r;
            if ((page + 1) * o.SearchPageSize >= result.Paging.Total) yield break;
        }
    }

    public async Task<IReadOnlyList<MlItem>> GetItemsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var list = new List<MlItem>();
        foreach (var chunk in ids.Distinct().Chunk(20))
        {
            await using var lease = await limiter.AcquireAsync(ct);
            var url = $"items?ids={string.Join(',', chunk)}&attributes=id,title,price,sold_quantity,listing_type_id,shipping,seller_id,thumbnail,permalink,status,attributes";
            var wrapped = await http.GetFromJsonAsync<List<MlMultigetEnvelope>>(url, Json, ct) ?? [];
            list.AddRange(wrapped.Where(w => w.Code == 200 && w.Body is not null).Select(w => w.Body!));
        }
        return list;
    }
    // GetSellerAsync / GetVisitsLast30dAsync análogos; 404 → null.
}
```

Modelos JSON em `Marketplaces/MercadoLivre/Models/` (`MlSearchResponse`, `MlSearchItem`, `MlItem`, `MlUser`, `MlMultigetEnvelope`) com `[JsonPropertyName]` snake_case — apenas os campos usados.

### 5. Mapper

`Marketplaces/MercadoLivre/MercadoLivreMapper.cs`
```csharp
public static class MercadoLivreMapper
{
    public static MarketplaceListingDto ToListing(MlItem i, DateTimeOffset now) => new(
        PlatformCode.MercadoLivre, i.Id, i.Permalink, i.Title, i.Price,
        i.SoldQuantity, Rating: null, i.Shipping?.FreeShipping ?? false,
        ListingType: i.ListingTypeId switch { "gold_pro" => "premium", "gold_special" => "classico", var x => x },
        i.Thumbnail, i.SellerId.ToString(),
        i.Attributes?.Where(a => a.ValueName is not null).ToDictionary(a => a.Id.ToLowerInvariant(), a => a.ValueName!) ?? new(),
        now);

    public static SellerDto ToSeller(MlUser u) => new(PlatformCode.MercadoLivre, u.Id.ToString(), u.Nickname,
        Rating: u.SellerReputation?.Transactions?.Ratings?.Positive is { } p ? Math.Round((decimal)p * 5, 2) : null,
        ReviewsCount: u.SellerReputation?.Transactions?.Total ?? 0,
        SalesCount: u.SellerReputation?.Transactions?.Completed ?? 0,
        LevelId: u.SellerReputation?.LevelId);
}
```

### 6. Fixtures

Gravar respostas reais (token removido) em `tests/ChinaMarket.ScraperTests/Fixtures/mercadolivre/api/`: `search_fone-tws.json`, `items_multiget.json`, `users_123.json`, `search_empty.json`, `error_429.json`.

## Critérios de aceite

- **Given** tokens válidos no banco **When** `SearchAsync("fone tws bluetooth")` **Then** retorna até 150 itens em ≤ 3 requisições com `Authorization: Bearer`.
- **Given** access token expirado (`ExpiresAt` < agora + 5 min) **When** qualquer chamada **Then** o handler faz 1 `POST oauth/token` e persiste os novos tokens criptografados (o valor salvo não contém a string do access token em claro).
- **Given** API responde `401` **When** a requisição é repetida após refresh e falha de novo **Then** lança `HttpRequestException` (não entra em loop).
- **Given** API responde `429` com `Retry-After: 2` **When** o client é chamado **Then** aguarda ≥ 2 s e tenta de novo (máx. 3 vezes).
- **Given** `RequestsPerSecond = 5` **When** 20 chamadas concorrentes **Then** duração total ≥ 3 s.
- **Given** `listing_type_id = gold_pro` **Then** `ListingType = "premium"`; `gold_special` → `"classico"`.
- **Given** nenhum `platform_account` ML **Then** `MercadoLivreNotAuthorizedException` com instrução de autorização.

## Testes

`tests/ChinaMarket.ScraperTests/MercadoLivre/MercadoLivreApiClientTests.cs` (xUnit + `MockHttpMessageHandler` do RichardSzalay.MockHttp):
- `Search_PaginatesUntilTotal`, `Search_StopsOnEmptyPage`, `Items_ChunksBy20`, `Mapper_MapsListingType`, `Mapper_SellerRating`.
- `AuthHandler_RefreshesWhenExpiring` (FakeTimeProvider), `AuthHandler_RetriesOnceOn401`, `AuthHandler_SingleRefreshUnderConcurrency` (10 tasks → 1 POST token).
- `Resilience_HonorsRetryAfter`.
- `[Trait("Category","Live")] Search_RealApi` só com `ML_CLIENT_ID` definido.

## Definition of Done

- [ ] `MercadoLivreOptions`, `AddMercadoLivreApi`, client, handler, token store, rate limiter e mapper implementados nos caminhos acima.
- [ ] Migration `AddOAuthTokensToPlatformAccount` criada (Core) e aplicada em dev.
- [ ] Página `MlOAuth.razor` para autorização inicial funcionando (Admin).
- [ ] `ClientSecret` ausente de qualquer `appsettings*.json` (`grep` na CI passa).
- [ ] Fixtures JSON gravadas e todos os testes offline verdes: `dotnet test tests/ChinaMarket.ScraperTests --filter Category!=Smoke&Category!=Live`.
- [ ] README do worker documenta criação da app no DevCenter, escopos e procedimento de reautorização.

## Riscos e observações

- **Campos removidos da API pública**: o ML restringiu `sold_quantity` e dados de busca sem token em 2024/2025. Se `sold_quantity` vier `null`, o pipeline (02-04) mantém o valor anterior e marca `attributes.sold_source = "unknown"`; o fallback 02-02 preenche pela página.
- **Refresh token de uso único**: perder a resposta do refresh (crash entre POST e `SaveAsync`) invalida a cadeia; mitigação: salvar antes de usar e alertar (`MercadoLivreNotAuthorizedException`) para reautorização manual.
- **Quotas**: limite por app não documentado publicamente (~1.500 req/min observado); manter `RequestsPerSecond` conservador.
- Não usar `access_token` em query string (deprecado); sempre header.

# 02 — Circuit breakers por domínio e saúde de proxies (ProxyPool residencial)

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | playwright-scraper |
| Depende de | 01-02 (SessionManager/ProxyPool básico), 01-03 (BlockDetector/`BlockedException`), 06-01 (SitePolicy.ProxyKind) |
| Estimativa | 2,5d |
| Status | todo |

## Objetivo

Transformar a Camada 2 (rede) e a Camada 5 (fallback) de §5.1 em mecanismos automáticos e mensuráveis: (a) um **circuit breaker Polly por domínio** que pausa todo o tráfego para um site após 5 bloqueios em 10 minutos por 30 minutos, dobrando a cada reincidência (§5.3); (b) um **health_score por proxy com decaimento temporal**, quarentena e `banned_until`; (c) um `ProxyPool` com interface de provedor residencial e uma implementação concreta para provedor genérico com *sticky session* por usuário (`user-xxx-session-yyy`); (d) a métrica `block_rate_by_proxy` exposta via OpenTelemetry.

## Contexto (trechos da arquitetura relevantes)

- §5.1 Camada 2: "Pool de proxies residenciais BR para ML/Shopee"; "Sticky session: mesmo IP por sessão por ≥ 30 min"; "Health score por proxy; quarentena ao detectar bloqueio".
- §5.1 Camada 5: "Circuit breaker por domínio: pausa 30–120 min após N bloqueios".
- §5.3 Regras operacionais: "Circuit breaker (Polly) por domínio: 5 bloqueios em 10 min → pausa 30 min → dobra a cada reincidência"; "Proxies: mínimo 20 IPs residenciais BR rotativos; custo R$ 150–400/mês (5–10 GB)"; métrica `block_rate_by_proxy`.
- §5.3 `BlockDetector.Inspect` → `HardBlock | Captcha | SuspiciousEmpty | None`.
- §2.1 `PROXY { host, port, type, country, health_score, last_used_at, banned_until }`; `BOT_SESSION.proxy_id`; `SCRAPE_RUN.blocks_detected`.
- §4.3 Retry: "falha de rede → nova sessão/proxy".
- Agente `playwright-scraper`: "em `HardBlock`/`Captcha` registre em `scrape_run.blocks_detected`, marque o proxy e lance `BlockedException` (o circuit breaker Polly cuida do resto)".

## Escopo — dentro / fora

**Dentro**
- `DomainCircuitBreaker` (Polly v8 `ResiliencePipeline` por domínio, estado compartilhado via Redis para valer entre réplicas de worker).
- `ProxyHealthService`: score 0–100 com decaimento, eventos `Success/SoftBlock/HardBlock/Captcha/NetworkError`, quarentena e ban.
- `IProxyProvider` + `GenericResidentialProxyProvider` (sticky por `session id` no username, país BR/US) + `StaticProxyProvider` (IP fixo Rakumart).
- `ProxyPool.LeaseAsync/ReturnAsync` com seleção ponderada por score e `ProxyKind`.
- Métricas OTel: `chinamarket_block_total{platform,proxy_id,signal}`, `chinamarket_proxy_health_score{proxy_id}`, `chinamarket_circuit_state{domain}`.
- Tela Operações: chips de saúde de proxies já existem (04-05); acrescentar coluna "circuito" e botão "Reabrir circuito" em `ScrapeOpsService`.

**Fora**
- Fingerprint/rotação de conta (06-01); dashboards Grafana (06-05); contratação do provedor (decisão comercial, ver custos em 06-08).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Entidade `Proxy` — campos adicionais (migration `Hardening_ProxyHealth`)

`src/ChinaMarket.Core/Entities/Proxy.cs` — adicionar:
```csharp
public string Provider { get; set; } = "static";      // static | generic-residential
public string? SessionKey { get; set; }               // sticky id do provedor
public string Kind { get; set; } = "ResidentialBr";   // enum ProxyKind como string
public int SuccessCount { get; set; }
public int BlockCount { get; set; }
public DateTimeOffset? QuarantinedUntil { get; set; }
public DateTimeOffset HealthUpdatedAt { get; set; }
```
Índice: `(kind, banned_until, quarantined_until, health_score DESC)`. `HasConversion<string>()` para `Kind`.

### 2. Provedor de proxies

`src/ChinaMarket.Scraping.Core/Proxies/IProxyProvider.cs`
```csharp
public interface IProxyProvider
{
    string Name { get; }
    /// <summary>Cria/renova N endpoints sticky; cada endpoint mantém o mesmo IP de saída por ≥ 30 min.</summary>
    Task<IReadOnlyList<ProxyEndpoint>> ProvisionAsync(ProxyKind kind, int count, CancellationToken ct);
    Task<ProxyUsage> GetUsageAsync(CancellationToken ct);   // GB consumidos no mês (para 06-08)
}

public sealed record ProxyEndpoint(string Host, int Port, string Username, string Password, string Country, string SessionKey);
```

`src/ChinaMarket.Scraping.Core/Proxies/GenericResidentialProxyProvider.cs` — padrão de mercado (Bright Data/Smartproxy/IPRoyal usam o mesmo esquema): gateway único, país e sessão codificados no usuário.
```csharp
public sealed class GenericResidentialProxyProvider(IOptions<ProxyProviderOptions> opt, HttpClient http) : IProxyProvider
{
    public string Name => "generic-residential";

    public Task<IReadOnlyList<ProxyEndpoint>> ProvisionAsync(ProxyKind kind, int count, CancellationToken ct)
    {
        var o = opt.Value;
        var country = kind == ProxyKind.ResidentialBrUs && Random.Shared.Next(2) == 0 ? "us" : "br";
        var list = Enumerable.Range(0, count).Select(_ =>
        {
            var session = $"ah{Guid.NewGuid():N}"[..16];
            // ex.: user-customer-country-br-session-ah1234-sesstime-30
            var user = o.UsernameTemplate.Replace("{country}", country).Replace("{session}", session).Replace("{minutes}", o.StickyMinutes.ToString());
            return new ProxyEndpoint(o.Gateway, o.Port, user, o.Password, country.ToUpperInvariant(), session);
        }).ToList();
        return Task.FromResult<IReadOnlyList<ProxyEndpoint>>(list);
    }

    public async Task<ProxyUsage> GetUsageAsync(CancellationToken ct)
    {
        if (o.UsageApiUrl is null) return ProxyUsage.Unknown;
        var json = await http.GetFromJsonAsync<JsonElement>(o.UsageApiUrl, ct);
        return new ProxyUsage(json.GetProperty("used_gb").GetDecimal(), json.GetProperty("limit_gb").GetDecimal());
    }
}

public sealed class ProxyProviderOptions
{
    public string Gateway { get; set; } = "";         // ex.: gate.provider.io
    public int Port { get; set; } = 7777;
    public string UsernameTemplate { get; set; } = "user-{customer}-country-{country}-session-{session}-sesstime-{minutes}";
    public string Password { get; set; } = "";        // vem do cofre (06-06)
    public int StickyMinutes { get; set; } = 30;
    public string? UsageApiUrl { get; set; }
    public int PoolSizeBr { get; set; } = 20;
    public int PoolSizeUs { get; set; } = 5;
}
```
`StaticProxyProvider` devolve o IP fixo do `appsettings` (`Proxies:Static:Url`) para `ProxyKind.FixedIp` (Rakumart) ou `null` (sem proxy).

### 3. Health score com decaimento

`src/ChinaMarket.Scraping.Core/Proxies/ProxyHealthService.cs`
```csharp
public sealed class ProxyHealthService(IDbContextFactory<AppDbContext> factory, ProxyMetrics metrics, IOptions<ProxyHealthOptions> opt)
{
    // score ∈ [0,100]; decaimento exponencial em direção a 70 (neutro) com meia-vida de 6h
    public async Task ReportAsync(int proxyId, PlatformCode platform, ProxyOutcome outcome, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var p = await db.Proxies.FirstAsync(x => x.Id == proxyId, ct);
        var now = DateTimeOffset.UtcNow;
        var hours = (now - p.HealthUpdatedAt).TotalHours;
        var decayed = 70 + (p.HealthScore - 70) * Math.Pow(0.5, hours / opt.Value.HalfLifeHours);

        var delta = outcome switch
        {
            ProxyOutcome.Success      => +2,
            ProxyOutcome.NetworkError => -5,
            ProxyOutcome.SoftBlock    => -10,   // SuspiciousEmpty
            ProxyOutcome.Captcha      => -20,
            ProxyOutcome.HardBlock    => -35,   // 403/429
            _ => 0
        };
        p.HealthScore = (int)Math.Clamp(decayed + delta, 0, 100);
        p.HealthUpdatedAt = now; p.LastUsedAt = now;
        if (outcome == ProxyOutcome.Success) p.SuccessCount++; else if (outcome >= ProxyOutcome.SoftBlock) p.BlockCount++;

        if (p.HealthScore < opt.Value.QuarantineBelow)          // 40
            p.QuarantinedUntil = now.AddMinutes(opt.Value.QuarantineMinutes); // 60
        if (p.HealthScore < opt.Value.BanBelow || outcome == ProxyOutcome.HardBlock && p.BlockCount >= 3 && p.SuccessCount == 0) // 15
            p.BannedUntil = now.AddHours(opt.Value.BanHours);   // 24

        await db.SaveChangesAsync(ct);
        metrics.RecordOutcome(platform, proxyId, outcome);
        metrics.SetHealth(proxyId, p.HealthScore);
    }
}
```
Job Hangfire `ProxyJanitorJob` (a cada 15 min): remove quarentena vencida, marca `banned_until < now` como `health_score = 50` (reabilitado com desconfiança) e reprovisiona via `IProxyProvider` quando `count(kind, saudáveis) < PoolSize × 0,7`.

### 4. `ProxyPool` — seleção ponderada

`src/ChinaMarket.Scraping.Core/Proxies/ProxyPool.cs`
```csharp
public async Task<Proxy?> LeaseAsync(ProxyKind kind, CancellationToken ct)
{
    if (kind == ProxyKind.FixedIp) return await staticProvider.GetAsync(ct);
    await using var db = await factory.CreateDbContextAsync(ct);
    var now = DateTimeOffset.UtcNow;
    var candidates = await db.Proxies.AsNoTracking()
        .Where(p => p.Kind == kind.ToString()
                 && (p.BannedUntil == null || p.BannedUntil < now)
                 && (p.QuarantinedUntil == null || p.QuarantinedUntil < now))
        .OrderByDescending(p => p.HealthScore).ThenBy(p => p.LastUsedAt).Take(10).ToListAsync(ct);
    if (candidates.Count == 0) throw new NoHealthyProxyException(kind);
    // roleta ponderada por score² para favorecer saudáveis sem starvation
    var weights = candidates.Select(p => (double)p.HealthScore * p.HealthScore).ToArray();
    var r = Random.Shared.NextDouble() * weights.Sum(); var acc = 0d;
    for (var i = 0; i < candidates.Count; i++) { acc += weights[i]; if (r <= acc) return candidates[i]; }
    return candidates[^1];
}
```
Lock de uso simultâneo: `SET NX lock:proxy:{id} 1 EX 1800` para garantir 1 identidade por proxy sticky (§5.3 "nunca misturar cookies de uma identidade com IP de outra").

### 5. Circuit breaker por domínio (Polly v8, estado no Redis)

`src/ChinaMarket.Scraping.Core/Resilience/DomainCircuitBreaker.cs`
```csharp
public sealed class DomainCircuitBreaker(IConnectionMultiplexer redis, CircuitMetrics metrics, IOptions<CircuitOptions> opt, ILogger<DomainCircuitBreaker> log)
{
    private readonly ConcurrentDictionary<string, ResiliencePipeline> _pipelines = new();

    public ResiliencePipeline For(string domain) => _pipelines.GetOrAdd(domain, d =>
        new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                ShouldHandle = new PredicateBuilder().Handle<BlockedException>(),
                FailureRatio = 1.0,                              // contamos só BlockedException
                MinimumThroughput = opt.Value.BlocksToOpen,      // 5
                SamplingDuration = opt.Value.Window,             // 10 min
                BreakDurationGenerator = async args =>
                {
                    var n = await IncrTripCountAsync(d);           // Redis INCR circuit:{d}:trips (EXPIRE 24h)
                    var dur = TimeSpan.FromMinutes(Math.Min(opt.Value.BaseBreakMinutes * Math.Pow(2, n - 1), opt.Value.MaxBreakMinutes)); // 30, 60, 120 (cap)
                    await redis.GetDatabase().StringSetAsync($"circuit:{d}:open_until", DateTimeOffset.UtcNow.Add(dur).ToUnixTimeSeconds(), dur);
                    return dur;
                },
                OnOpened = a => { metrics.SetState(d, 1); log.LogWarning("Circuito {Domain} ABERTO por {Break}", d, a.BreakDuration); return default; },
                OnClosed = a => { metrics.SetState(d, 0); log.LogInformation("Circuito {Domain} fechado", d); return default; },
                OnHalfOpened = _ => { metrics.SetState(d, 2); return default; }
            }).Build());

    /// <summary>Consulta distribuída: outra réplica pode ter aberto o circuito.</summary>
    public async Task EnsureClosedAsync(string domain, CancellationToken ct)
    {
        var until = await redis.GetDatabase().StringGetAsync($"circuit:{domain}:open_until");
        if (until.HasValue && DateTimeOffset.FromUnixTimeSeconds((long)until) > DateTimeOffset.UtcNow)
            throw new CircuitOpenException(domain, DateTimeOffset.FromUnixTimeSeconds((long)until));
    }
}
```
Uso no scraper base (`ScraperBase.NavigateAsync`):
```csharp
await breaker.EnsureClosedAsync(domain, ct);
await breaker.For(domain).ExecuteAsync(async token =>
{
    await throttle.WaitAsync(domain, token);
    var resp = await page.GotoAsync(url, new() { WaitUntil = WaitUntilState.DOMContentLoaded });
    var signal = blockDetector.Inspect(resp, await page.ContentAsync());
    if (signal is BlockSignal.HardBlock or BlockSignal.Captcha)
    {
        await health.ReportAsync(session.ProxyId, platform, signal.ToProxyOutcome(), token);
        throw new BlockedException(domain, signal, url);
    }
    await health.ReportAsync(session.ProxyId, platform, signal == BlockSignal.SuspiciousEmpty ? ProxyOutcome.SoftBlock : ProxyOutcome.Success, token);
}, ct);
```
O consumer MassTransit trata `CircuitOpenException`/`BrokenCircuitException` com `context.Redeliver(openUntil - now + jitter)` (sem contar como retry) e grava `scrape_run.status='paused_circuit'`. Trips zeram (`DEL circuit:{d}:trips`) após 24h sem abertura (job `ProxyJanitorJob`).

### 6. Métricas

`src/ChinaMarket.Scraping.Core/Telemetry/ProxyMetrics.cs` — `Meter("ChinaMarket.Scraping")`:
- `Counter<long> chinamarket_block_total` tags `platform`, `proxy_id`, `signal`;
- `Counter<long> chinamarket_request_total` tags `platform`, `proxy_id` (denominador de `block_rate_by_proxy = block_total / request_total`, calculado no Grafana em 06-05);
- `ObservableGauge<int> chinamarket_proxy_health_score` tag `proxy_id` (lido do cache em memória atualizado por `SetHealth`);
- `ObservableGauge<int> chinamarket_circuit_state` tag `domain` (0 fechado, 1 aberto, 2 meio-aberto).

### 7. Operações (Web)

`ScrapeOpsService`: `GetCircuitsAsync()` (lê `circuit:*:open_until` do Redis) e `ReopenCircuitAsync(domain, userId)` (apaga chaves + grava `audit_log` de 06-06). Em `Components/Pages/Ops.razor`, `MudSimpleTable` com domínio, estado, abre até, trips/24h, botão "Reabrir" (`MudDialog` de confirmação). Proxies: colunas `health_score` (`MudProgressLinear` colorida < 40 vermelho), quarentena, ban, provedor.

## Critérios de aceite (Given/When/Then)

1. **Given** 5 `BlockedException` para `shopee.com.br` em 10 min, **When** a 6ª navegação é tentada, **Then** `BrokenCircuitException` é lançada sem tocar a rede e `circuit:shopee.com.br:open_until` ≈ now+30 min.
2. **Given** circuito reaberto e novo estouro dentro de 24h, **When** abre de novo, **Then** a duração é 60 min; terceira vez 120 min; quarta permanece 120 (cap).
3. **Given** réplica B do worker e circuito aberto pela réplica A, **When** B chama `EnsureClosedAsync`, **Then** lança `CircuitOpenException` com o mesmo `open_until`.
4. **Given** proxy com score 70 há 12h sem uso e `HalfLife=6h`, **When** reporta `HardBlock`, **Then** score = 70 + 0 − 35 = 35 → quarentena de 60 min.
5. **Given** proxy com score 90 e reportes `HardBlock` ×3 consecutivos, **When** processados, **Then** score ≈ 90→55→20→0 e `banned_until` = now+24h na 3ª.
6. **Given** 20 proxies BR saudáveis e 1 em quarentena, **When** `LeaseAsync(ResidentialBr)` ×1000, **Then** o proxy em quarentena nunca é retornado e o de maior score é o mais frequente (teste estatístico, p > 0,3 vs. esperado).
7. **Given** `ProxyKind.FixedIp`, **When** `LeaseAsync`, **Then** retorna o IP estático sem consultar o banco.
8. **Given** pool com 10 proxies saudáveis e `PoolSizeBr=20`, **When** `ProxyJanitorJob` executa, **Then** `IProxyProvider.ProvisionAsync(ResidentialBr, 10)` é chamado e os endpoints são persistidos com `provider='generic-residential'`.

## Testes

- `tests/ChinaMarket.UnitTests/Scraping/ProxyHealthServiceTests.cs` (Testcontainers PostgreSQL + `FakeTimeProvider`): decaimento, deltas, quarentena, ban, reabilitação.
- `tests/ChinaMarket.UnitTests/Scraping/ProxyPoolTests.cs`: filtros, roleta ponderada (seed fixa), `NoHealthyProxyException`, lock Redis (Testcontainers).
- `tests/ChinaMarket.UnitTests/Scraping/DomainCircuitBreakerTests.cs` (Testcontainers Redis): abertura, dobra, cap, distribuição entre duas instâncias, reset de trips.
- `tests/ChinaMarket.UnitTests/Scraping/GenericResidentialProxyProviderTests.cs`: template de username, sticky distinto por endpoint, país BR/US.
- `tests/ChinaMarket.ScraperTests/Resilience/ScraperBaseBlockFlowTests.cs`: servidor de fixture devolvendo 403 → `BlockedException`, `ReportAsync(HardBlock)` chamado, `scrape_run.blocks_detected` incrementado.

## Definition of Done (checklist)

- [ ] Migration `Hardening_ProxyHealth` aplicada; entidade e configuração EF atualizadas
- [ ] `IProxyProvider` + `GenericResidentialProxyProvider` + `StaticProxyProvider` registrados via `ProxyProviderOptions` (senha vinda do cofre)
- [ ] `ProxyHealthService` com decaimento/quarentena/ban e `ProxyJanitorJob` agendado (`*/15 * * * *`)
- [ ] `ProxyPool.LeaseAsync` ponderado + lock sticky `lock:proxy:{id}`
- [ ] `DomainCircuitBreaker` Polly v8 com estado no Redis, usado por `ScraperBase` e Purchase Worker; consumer faz `Redeliver` em circuito aberto
- [ ] Métricas `chinamarket_block_total`, `chinamarket_request_total`, `chinamarket_proxy_health_score`, `chinamarket_circuit_state` visíveis no endpoint OTLP
- [ ] Tela Operações mostra circuitos e permite reabrir com auditoria
- [ ] Testes listados verdes; `dotnet build -warnaserror` limpo

## Riscos e observações

- **Falso bloqueio por DOM vazio**: `SuspiciousEmpty` penaliza o proxy em −10 mesmo quando a causa é seletor quebrado. O smoke test (06-03) deve rodar antes de culpar proxies; considerar ignorar `SoftBlock` na saúde quando o smoke do dia falhou.
- **Circuito aberto trava a fila**: com `PrefetchCount=1` e `Redeliver`, mensagens ficam circulando; limitar `Redeliver` a 6 vezes e então mandar para DLQ com alerta.
- **Sticky expira**: provedores encerram a sessão após `sesstime`; o `PlaywrightSessionFactory` deve tratar `net::ERR_PROXY_CONNECTION_FAILED` como `NetworkError` (−5) e reprovisionar o endpoint, não banir.
- **Custo**: decaimento para 70 garante que proxies caros não fiquem inutilizados por um dia ruim; ban de 24h só em evidência forte.
- **Polly `MinimumThroughput` mínimo é 2** e `SamplingDuration` mínimo 0,5 s — valores de produção (5/10 min) são válidos; em testes usar `TimeProvider` fake.

# 04 — Solver de CAPTCHA (ICaptchaSolver) e fila humana com noVNC

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | playwright-scraper |
| Depende de | 01-03 (BlockDetector), 05-02 (Purchase Worker: estado `AwaitingHuman`, `ResolveCaptchaAsync`), 05-04 (OrderHub/timeline), 06-02 (health de proxy) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Dar ao sistema uma resposta automática e barata à Camada 5 (§5.1): quando `BlockDetector` acusa CAPTCHA, um `CaptchaGate` identifica o tipo (slider AliExpress, hCaptcha, reCAPTCHA v2, Shopee image/slider), tenta resolver via `ICaptchaSolver` (2Captcha ou CapSolver, escolhido por configuração) respeitando **limites de custo diário**, e — se não conseguir ou se o tipo não for suportado — encaminha para a **fila humana**: registro em `human_task` com screenshot e instruções, notificação (06-03 `INotifier`) e, opcionalmente, acesso ao navegador *headed* por noVNC embutido na tela de Pedidos/Operações. A sessão resolvida é persistida (`storageState`) para não repetir o desafio.

## Contexto (trechos da arquitetura relevantes)

- §5.1 Camada 5: "Solver de CAPTCHA via API"; "Fila humana: screenshot + VNC no dashboard".
- §5.2 AliExpress: "slider CAPTCHA … solver para slider"; Shopee: "JS challenge, exige login".
- §4.1 sequência: "S-->>W: CAPTCHA / 2FA? → W->>HUB: Evento AwaitingHuman (screenshot) → U->>FE: Resolve CAPTCHA/2FA via VNC ou informa código → W->>SM: Persiste novo storageState".
- §4.2 estados `Running → AwaitingHuman → Running`. §4.3 timeout de 15 min do job de compra.
- §6 Pedidos: botão "Resolver CAPTCHA" (iframe noVNC opcional). `OrderService.ResolveCaptchaAsync(id, code)`.
- §7 Workers em imagem `mcr.microsoft.com/playwright/dotnet:v1.4x-jammy`; Purchase Worker "headed opcional".
- §1 Ext: "Solver de CAPTCHA 2Captcha / CapSolver".

## Escopo — dentro / fora

**Dentro**
- `CaptchaDetector` (classificação por DOM/URL/iframe src) e `CaptchaChallenge` record.
- `ICaptchaSolver` + `TwoCaptchaSolver` + `CapSolverSolver` (HTTP, polling) + `NullCaptchaSolver`.
- `CaptchaGate` (orquestra: detectar → solver → injetar token/arrastar slider → verificar → fallback humano) com `CaptchaBudget` (Redis) e métrica `captcha_rate`.
- Tabela `human_task` + `HumanTaskService` + componente `HumanTasks.razor` (fila) + integração na timeline do pedido.
- Perfil Compose `novnc`: worker-purchase headed com Xvfb + x11vnc + noVNC; iframe na UI atrás de feature flag.
- Resolução de slider com movimento humano (reuso de `HumanBehavior.MoveMouseAsync`).

**Fora**
- 2FA/TOTP automático no login (já em 05-02 via cofre); resolver CAPTCHA de pagamento (o bot não chega lá — human-in-the-loop); treinamento de modelo próprio.

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Detecção e modelo

`src/ChinaMarket.Scraping.Core/Captcha/CaptchaChallenge.cs`
```csharp
public enum CaptchaKind { None, AliExpressSlider, ShopeeSlider, HCaptcha, ReCaptchaV2, ReCaptchaV3, ImageGrid, Unknown }

public sealed record CaptchaChallenge(CaptchaKind Kind, string PageUrl, string? SiteKey, IFrameLocator? Frame, ILocator? SliderHandle, ILocator? SliderTrack);

public sealed class CaptchaDetector(SelectorSet sel)
{
    public async Task<CaptchaChallenge> DetectAsync(IPage page)
    {
        var url = page.Url;
        if (await page.Locator(sel["captcha.aliSliderHandle"]).CountAsync() > 0 || url.Contains("punish?x5secdata"))
            return new(CaptchaKind.AliExpressSlider, url, null, null, page.Locator(sel["captcha.aliSliderHandle"]), page.Locator(sel["captcha.aliSliderTrack"]));
        var hc = page.FrameLocator("iframe[src*='hcaptcha.com']");
        if (await page.Locator("iframe[src*='hcaptcha.com']").CountAsync() > 0)
            return new(CaptchaKind.HCaptcha, url, await page.GetAttributeAsync("[data-sitekey]", "data-sitekey"), hc, null, null);
        if (await page.Locator("iframe[src*='recaptcha/api2/anchor']").CountAsync() > 0)
            return new(CaptchaKind.ReCaptchaV2, url, await page.GetAttributeAsync(".g-recaptcha", "data-sitekey"), null, null, null);
        if (await page.Locator(sel["captcha.shopeeSlider"]).CountAsync() > 0)
            return new(CaptchaKind.ShopeeSlider, url, null, null, page.Locator(sel["captcha.shopeeSliderHandle"]), page.Locator(sel["captcha.shopeeSliderTrack"]));
        return new(CaptchaKind.None, url, null, null, null, null);
    }
}
```
Seletores novos (`captcha.*`) adicionados aos `selectors.{site}.json` (06-03), marcados `critical:false`.

### 2. Interface e implementações do solver

`src/ChinaMarket.Scraping.Core/Captcha/ICaptchaSolver.cs`
```csharp
public interface ICaptchaSolver
{
    string Name { get; }
    bool Supports(CaptchaKind kind);
    /// <summary>Devolve token (hCaptcha/reCAPTCHA) ou coordenadas/offset (slider por imagem). Lança CaptchaUnsolvableException.</summary>
    Task<CaptchaSolution> SolveAsync(CaptchaTask task, CancellationToken ct);
    Task<decimal> GetBalanceAsync(CancellationToken ct);
}

public sealed record CaptchaTask(CaptchaKind Kind, string PageUrl, string? SiteKey, byte[]? BackgroundImage, byte[]? PuzzleImage, string? ProxyUrl, string UserAgent);
public sealed record CaptchaSolution(string? Token, int? SliderOffsetPx, decimal CostUsd, TimeSpan Elapsed, string ProviderTaskId);
```

`TwoCaptchaSolver` — `POST https://2captcha.com/in.php` (`method=userrecaptcha|hcaptcha|coordinates`, `json=1`, `proxy`/`proxytype` para vincular ao mesmo IP) e polling `GET /res.php?action=get&id=…` a cada 5 s, até `SolverOptions.TimeoutSeconds` (120). `CapSolverSolver` — `POST /createTask` (`ReCaptchaV2TaskProxyLess`, `HCaptchaTaskProxyLess`, `AntiAkamaiBMPTask` não usado) + `/getTaskResult`. Ambos via `IHttpClientFactory` nomeado com resiliência. Custo por tipo em `SolverOptions.PricesUsd` (para `CaptchaBudget` e 06-08): reCAPTCHA v2 ≈ US$ 1,0/1000 (2Captcha) / US$ 0,8 (CapSolver); hCaptcha ≈ US$ 1,0–1,5/1000; slider por coordenadas ≈ US$ 1,2/1000.

Registro: `services.AddCaptchaSolver(cfg)` escolhe por `Captcha:Provider` (`TwoCaptcha | CapSolver | None`) e injeta `ICaptchaSolver`.

### 3. Orçamento e métricas

`src/ChinaMarket.Scraping.Core/Captcha/CaptchaBudget.cs` — chaves Redis `captcha:spend:{yyyyMM}` (USD, `INCRBYFLOAT`) e `captcha:count:{platform}:{yyyyMMdd}`. `CaptchaOptions { MaxUsdPerMonth = 15, MaxPerDayPerPlatform = 60, MaxAttemptsPerChallenge = 2 }`. Estouro → pula solver e vai direto para fila humana com motivo `budget_exceeded`. Métricas OTel `Meter("ChinaMarket.Scraping")`: `chinamarket_captcha_total{platform,kind,outcome=solved|failed|human|budget}` (numerador de `captcha_rate` sobre `chinamarket_request_total`), `chinamarket_captcha_solve_seconds` (histograma), `chinamarket_captcha_cost_usd_total`.

### 4. `CaptchaGate` — orquestração

`src/ChinaMarket.Scraping.Core/Captcha/CaptchaGate.cs`
```csharp
public async Task<CaptchaOutcome> HandleAsync(IPage page, BotSession session, PlatformCode platform, HumanContext? human, CancellationToken ct)
{
    var ch = await detector.DetectAsync(page);
    if (ch.Kind == CaptchaKind.None) return CaptchaOutcome.NotPresent;
    metrics.Seen(platform, ch.Kind);

    for (var attempt = 1; attempt <= opt.MaxAttemptsPerChallenge && solver.Supports(ch.Kind); attempt++)
    {
        if (!await budget.TryReserveAsync(platform, opt.PricesUsd[ch.Kind], ct)) { metrics.Outcome(platform, ch.Kind, "budget"); break; }
        try
        {
            var task = await BuildTaskAsync(page, ch, session);        // screenshot das imagens do slider quando for o caso
            var sol = await solver.SolveAsync(task, ct);
            await ApplyAsync(page, ch, sol, ct);                        // injeta token ou arrasta slider
            await page.WaitForTimeoutAsync(1500);
            if ((await detector.DetectAsync(page)).Kind == CaptchaKind.None)
            {
                await sessions.PersistStateAsync(session, page.Context, ct);   // cookies pós-desafio
                await budget.CommitAsync(sol.CostUsd, ct);
                metrics.Outcome(platform, ch.Kind, "solved", sol.Elapsed);
                return CaptchaOutcome.Solved;
            }
        }
        catch (CaptchaUnsolvableException ex) { log.LogWarning(ex, "Solver falhou tentativa {A}", attempt); }
    }
    metrics.Outcome(platform, ch.Kind, "human");
    await health.ReportAsync(session.ProxyId, platform, ProxyOutcome.Captcha, ct);
    return await humanQueue.EscalateAsync(page, ch, session, human, ct);   // bloqueia até resolver ou timeout
}
```
`ApplyAsync`:
- **Token (hCaptcha/reCAPTCHA)**: `page.EvaluateAsync("t => { document.querySelector('[name=h-captcha-response],[name=g-recaptcha-response]').value = t; }", token)` e disparo do callback (`___grecaptcha_cfg.clients[0]…callback(t)` ou submit do form conforme `selectors.captcha.submit`).
- **Slider (offset)**: `HumanBehavior.MoveMouseAsync` até o *handle*, `Mouse.DownAsync`, trajetória em 25–40 passos com *overshoot* de 3–6 px e retorno, velocidade em curva ease-out, `Mouse.UpAsync`. Se `sol.SliderOffsetPx` for nulo (provedor não suporta), tentar heurística local: comparar screenshot do trilho com o *gap* via `SixLabors.ImageSharp` (diferença de bordas por coluna) — `LocalSliderHeuristic`, limitado a AliExpress.

### 5. Fila humana

Migration `Hardening_HumanTask`:
```sql
CREATE TABLE human_task (
    id               UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    kind             VARCHAR(20) NOT NULL,        -- captcha | 2fa | login_review
    platform_id      SMALLINT NOT NULL REFERENCES platform(id),
    purchase_order_id UUID REFERENCES purchase_order(id),
    bot_session_id   UUID REFERENCES bot_session(id),
    status           VARCHAR(12) NOT NULL DEFAULT 'open',  -- open | claimed | resolved | expired | cancelled
    reason           VARCHAR(40),                -- unsupported_kind | solver_failed | budget_exceeded
    screenshot_url   TEXT NOT NULL,
    instructions     TEXT NOT NULL,
    vnc_url          TEXT,                       -- quando perfil novnc ativo
    claimed_by       UUID, resolved_by UUID,
    resolution       JSONB,                      -- {code} para 2FA, {done:true} para VNC
    created_at       TIMESTAMPTZ DEFAULT now(), expires_at TIMESTAMPTZ NOT NULL, resolved_at TIMESTAMPTZ
);
```
`HumanQueue.EscalateAsync` (Scraping.Core): cria `human_task` (expira em 10 min para scrape, 15 min para compra — alinhado ao timeout do pedido), salva screenshot no blob, publica `OpsAlert("human_task", …)` e `OrderStepChanged(AwaitingHuman)` quando há pedido, notifica via `INotifier`, e **aguarda** (`Redis BLPOP human:resolve:{taskId}` com timeout) mantendo a página aberta. Ao receber resolução:
- `{done:true}` (humano resolveu no VNC) → verifica `DetectAsync == None`, persiste `storageState`, retorna `Solved`.
- `{code}` (2FA) → digita o código via `HumanBehavior.TypeAsync` no seletor `login.otpInput`.
- timeout → `status='expired'`, retorna `CaptchaOutcome.Abandoned` (scrape: `BlockedException`; compra: `Failed` com motivo).

Para scraping (sem humano de plantão), `CaptchaOptions.EscalateScrapesToHumans=false` por padrão: o scrape falha rápido com `BlockedException` e só compras/logins escalam.

`src/ChinaMarket.Web/Services/HumanTaskService.cs`: `GetOpenAsync()`, `ClaimAsync(id, userId)`, `ResolveAsync(id, userId, resolution)` (grava + `RPUSH human:resolve:{id}` + `audit_log`), `CancelAsync`. `OrderService.ResolveCaptchaAsync(orderId, code)` passa a delegar para `HumanTaskService.ResolveAsync` da task aberta do pedido.

### 6. UI

`Components/Pages/HumanTasks.razor` (`/fila-humana`, link no `NavMenu` com `MudBadge` de contagem via `OpsAlertBroadcaster`): `MudDataGrid` com tipo, site, pedido, motivo, expira em (`MudProgressLinear` regressiva), botões "Assumir", "Abrir". `Components/Dialogs/HumanTaskDialog.razor`: screenshot (`MudImage`, zoom), instruções, campo código (2FA), e — quando `vnc_url` presente e `Features:NoVnc=true` — `<iframe src="@task.VncUrl" style="width:100%;height:720px;border:0">`; botão "Concluído, continuar" chama `ResolveAsync(id, {done:true})`. Timeline do pedido (`Orders/{id}`) mostra `MudAlert` "Aguardando humano" com atalho para o diálogo.

### 7. Perfil Compose `novnc` (worker headed)

`docker-compose.yml` (trecho)
```yaml
  worker-purchase:
    build: { context: ., dockerfile: src/ChinaMarket.Worker.Purchase/Dockerfile }
    environment:
      - Purchase__Headless=${PURCHASE_HEADLESS:-true}
      - DISPLAY=:99
    profiles: ["workers"]

  worker-purchase-headed:
    extends: { service: worker-purchase }
    environment: [ "Purchase__Headless=false", "DISPLAY=:99", "Captcha__VncPublicUrl=https://ops.chinamarket.local/vnc/?autoconnect=1&path=websockify" ]
    entrypoint: ["/bin/sh", "-c", "Xvfb :99 -screen 0 1366x768x24 & x11vnc -display :99 -nopw -forever -shared -rfbport 5900 -localhost & exec dotnet ChinaMarket.Worker.Purchase.dll"]
    profiles: ["novnc"]

  novnc:
    image: ghcr.io/novnc/novnc:1.5.0   # ou theasp/novnc
    environment: [ "VNC_SERVER=worker-purchase-headed:5900" ]
    expose: ["8080"]
    profiles: ["novnc"]
```
Dockerfile do Purchase Worker adiciona `apt-get install -y xvfb x11vnc` (imagem Playwright já tem dependências gráficas). Caddy (06-09) faz `handle_path /vnc/* { reverse_proxy novnc:8080 }` protegido pelo cookie de autenticação do app (`forward_auth` para `/auth/check`, endpoint interno do Web que só valida o cookie Identity — não é API de negócio). `x11vnc -localhost` + rede interna do Compose garantem que o VNC nunca é exposto diretamente.

## Critérios de aceite (Given/When/Then)

1. **Given** página com iframe `hcaptcha.com` e `data-sitekey`, **When** `DetectAsync`, **Then** `Kind=HCaptcha` e `SiteKey` preenchido.
2. **Given** solver fake que devolve token válido, **When** `CaptchaGate.HandleAsync`, **Then** o textarea `h-captcha-response` recebe o token, `DetectAsync` retorna `None`, `PersistStateAsync` é chamado 1 vez e `chinamarket_captcha_total{outcome=solved}` incrementa.
3. **Given** `MaxUsdPerMonth=15` e gasto acumulado US$ 14,995, **When** novo desafio custa US$ 0,01, **Then** solver não é chamado e a task humana nasce com `reason='budget_exceeded'`.
4. **Given** solver falha 2 vezes (`MaxAttemptsPerChallenge=2`), **When** em contexto de compra, **Then** `human_task` criada, `OrderStepChanged(AwaitingHuman, screenshot)` publicado, `INotifier` acionado, e o pedido fica em `AwaitingHuman`.
5. **Given** task aberta e usuário clica "Concluído" após resolver no VNC, **When** `ResolveAsync({done:true})`, **Then** o worker desbloqueia em < 2 s, confirma ausência de CAPTCHA e o pedido volta a `Running`.
6. **Given** task expirada (15 min), **When** ninguém resolve, **Then** `status='expired'`, pedido `Failed` com motivo `captcha_timeout`, sessão liberada com `SessionOutcome.Blocked`.
7. **Given** `Captcha:Provider=None` e scrape, **When** CAPTCHA detectado, **Then** `BlockedException` imediata (sem fila humana), proxy penalizado (−20).
8. **Given** slider AliExpress na fixture com gap em x=187, **When** `LocalSliderHeuristic` roda, **Then** offset estimado ∈ [180, 194].

## Testes

- `tests/ChinaMarket.ScraperTests/Captcha/CaptchaDetectorTests.cs`: fixtures HTML com hCaptcha, reCAPTCHA, slider Ali, slider Shopee, nenhum.
- `tests/ChinaMarket.ScraperTests/Captcha/CaptchaGateTests.cs`: solver fake (sucesso, falha, lento), orçamento, persistência de estado, escalonamento (`HumanQueue` fake).
- `tests/ChinaMarket.UnitTests/Captcha/TwoCaptchaSolverTests.cs` / `CapSolverSolverTests.cs`: `HttpMessageHandler` fake simulando `CAPCHA_NOT_READY` → resultado; erro `ERROR_ZERO_BALANCE` → `CaptchaUnsolvableException`.
- `tests/ChinaMarket.UnitTests/Captcha/CaptchaBudgetTests.cs` (Testcontainers Redis): reserva/commit/rollback, virada de mês.
- `tests/ChinaMarket.UnitTests/Captcha/LocalSliderHeuristicTests.cs`: imagens sintéticas.
- `tests/ChinaMarket.UnitTests/Web/HumanTaskServiceTests.cs`: claim/resolve/expire, `RPUSH` no Redis, `audit_log`.
- `[Trait("Category","Live")]` `TwoCaptchaLiveTests` com `CAPTCHA_API_KEY`: resolve demo `https://2captcha.com/demo/hcaptcha` (custo ≈ US$ 0,001).

## Definition of Done (checklist)

- [ ] `CaptchaDetector` + seletores `captcha.*` nos 4 JSON
- [ ] `ICaptchaSolver` com `TwoCaptchaSolver`, `CapSolverSolver`, `NullCaptchaSolver`; provider por config; chave no cofre
- [ ] `CaptchaBudget` (mês USD + dia/plataforma) e métricas `chinamarket_captcha_*`
- [ ] `CaptchaGate` integrado em `ScraperBase` (após `BlockDetector`) e no login/compra do Purchase Worker
- [ ] Slider: aplicação com movimento humano + `LocalSliderHeuristic` para AliExpress
- [ ] Migration `Hardening_HumanTask`, `HumanQueue`, `HumanTaskService`, página `/fila-humana`, diálogo com código/VNC
- [ ] Perfil Compose `novnc` funcional (`docker compose --profile novnc up`), VNC só via Caddy autenticado
- [ ] `OrderService.ResolveCaptchaAsync` delegando para `HumanTaskService`
- [ ] Testes listados verdes; teste Live documentado no README

## Riscos e observações

- **ToS dos sites**: resolver CAPTCHA por API é a zona mais cinzenta (§5.4). Manter volume baixo (limite diário), preferir API oficial do ML e contato comercial com Rakumart; o orçamento de US$ 15/mês é um teto deliberadamente pequeno.
- **Token obtido com outro IP**: hCaptcha/reCAPTCHA vinculam token a IP/UA; sempre passar `proxy` e `userAgent` ao solver (2Captcha cobra mais por proxy). Taxa de sucesso esperada 70–85%.
- **Slider Shopee** tem *tracking* de trajetória do mouse no servidor; solver por coordenadas não basta. Se a taxa de sucesso < 40% após 2 semanas, desabilitar `Supports(ShopeeSlider)` e ir direto à fila humana.
- **noVNC compartilha um único display**: só 1 pedido headed por vez (já garantido pelo lock `lock:purchase:{platform}:{account}` e `prefetch=1`).
- **Segurança do VNC**: `-nopw` aceito apenas porque o socket está restrito à rede interna e o acesso passa por `forward_auth`; nunca publicar a porta 5900/8080 no host.
- **Humano fora do horário**: compras acontecem em horário comercial; tasks de madrugada expiram e o pedido volta a `Queued` por retry manual (§4.2 `Failed → Queued`).

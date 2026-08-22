# 03 — Smoke test diário de seletores e alertas de mudança de DOM

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | playwright-scraper + devops-infra |
| Depende de | 01-01 (scrapers + `selectors.*.json`), 00-06 (Hangfire), 04-05 (tela Operações), 06-02 (proxy/circuito para o smoke usar sessão real) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Detectar mudança de DOM nos 4 sites **antes** que os scrapers de produção falhem em massa. Um job Hangfire diário (`SelectorSmokeJob`) abre 1 página representativa por site, avalia cada seletor de `selectors.{site}.json`, compara o resultado com o *snapshot* aprovado (`selectors.{site}.snapshot.json`), grava o resultado em `selector_check` e dispara alerta (Telegram e/ou Slack via webhook + Snackbar persistente na tela Operações) quando um seletor crítico deixa de resolver ou quando o hash estrutural da página muda acima do limiar. Os arquivos de seletores passam a ter `version` e `CHANGELOG` obrigatórios.

## Contexto (trechos da arquitetura relevantes)

- §5.3 Regras operacionais: "Todos os seletores ficam em arquivos `selectors.{site}.json` versionados; teste *smoke* diário (Hangfire) abre 1 página por site e alerta no Slack/Telegram quando o DOM muda".
- §9 Riscos: "Mudança de DOM nos sites → Scrapers quebram → Seletores externos versionados, smoke test diário, interceptação de XHR/JSON em vez de DOM".
- §4.3: "falha de seletor → DLQ + alerta".
- §6 Tela Operações: "saúde dos scrapers, proxies, taxa de bloqueio, últimas execuções"; `MudSnackbar` global.
- §1.1 Scheduler: Hangfire dentro do app Blazor.
- Agente `playwright-scraper`: "Cada site tem … `Selectors/{site}.selectors.json` — nenhum seletor hard-coded em C#"; teste de fumaça `Category=Smoke` só com `SCRAPER_SMOKE=1`.

## Escopo — dentro / fora

**Dentro**
- Esquema versionado de `selectors.{site}.json` (`version`, `updatedAt`, `critical`, `kind`, `expect`).
- `SelectorSmokeJob` (Hangfire, 1× ao dia, 06:30 BRT) + execução sob demanda via Operações.
- `SelectorProbe` (Playwright) que avalia cada seletor e produz `SelectorReport`.
- Snapshot estrutural (hash de tags/classes/atributos `data-*` do container principal) com limiar de similaridade.
- Tabela `selector_check` + `INotifier` (Telegram, Slack) + `OpsAlertBroadcaster` (Redis Pub/Sub → Snackbar).
- `CHANGELOG.selectors.md` e verificação de versão no CI.

**Fora**
- Auto-correção de seletores por LLM (ideia futura); alertas de métricas (06-05); reprocessamento de runs que falharam.

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Esquema versionado dos seletores

`src/ChinaMarket.Scraping.Core/Selectors/selectors.shopee.json` (exemplo; aplicar aos 4 sites)
```json
{
  "$schema": "./selectors.schema.json",
  "site": "SHOPEE",
  "version": "2026.08.12",
  "updatedAt": "2026-08-12T14:00:00-03:00",
  "smoke": { "url": "https://shopee.com.br/search?keyword=capinha%20iphone%2015", "requiresLogin": true, "rootSelector": "main" },
  "selectors": {
    "home.searchBox":      { "css": "input.shopee-searchbar-input__input", "critical": true,  "kind": "element", "expect": { "min": 1 } },
    "search.resultCard":   { "css": "[data-sqe='item']",                   "critical": true,  "kind": "element", "expect": { "min": 10 } },
    "search.xhr":          { "xhr": "/api/v4/search/search_items",          "critical": true,  "kind": "xhr",     "expect": { "jsonPath": "$.items[0].item_basic.itemid" } },
    "product.title":       { "css": "h1[class*='title'], section h1",       "critical": true,  "kind": "text",    "expect": { "minLength": 10 } },
    "product.price":       { "css": "section [class*='price']",             "critical": true,  "kind": "text",    "expect": { "regex": "R\\$\\s?\\d" } },
    "product.sold":        { "css": "[class*='sold'], [class*='vendido']",   "critical": false, "kind": "text",    "expect": { "regex": "\\d" } },
    "product.rating":      { "css": "[class*='rating'] [class*='value']",    "critical": false, "kind": "text",    "expect": { "regex": "\\d[.,]\\d" } }
  }
}
```
`selectors.schema.json` (JSON Schema draft 2020-12) validado em teste unitário. `SelectorSet` (C#) ganha `Version`, `Smoke`, e cada `SelectorDef` tem `Critical`, `Kind`, `Expect`. Os parsers existentes continuam acessando `sel["product.title"]` (indexador devolve `css`).

### 2. Entidade `selector_check` (migration `Hardening_SelectorCheck`)

```sql
CREATE TABLE selector_check (
    id            BIGSERIAL PRIMARY KEY,
    platform_id   SMALLINT NOT NULL REFERENCES platform(id),
    selectors_version VARCHAR(20) NOT NULL,
    status        VARCHAR(12) NOT NULL,       -- ok | degraded | broken | blocked | error
    critical_failed INT NOT NULL DEFAULT 0,
    optional_failed INT NOT NULL DEFAULT 0,
    structure_similarity NUMERIC(5,4),        -- 0..1 vs snapshot aprovado
    report        JSONB NOT NULL,             -- [{key, ok, count, sample, error}]
    screenshot_url TEXT,
    duration_ms   INT,
    checked_at    TIMESTAMPTZ DEFAULT now()
);
CREATE INDEX ix_selector_check_platform_time ON selector_check (platform_id, checked_at DESC);
```

### 3. `SelectorProbe`

`src/ChinaMarket.Scraping.Core/Selectors/SelectorProbe.cs`
```csharp
public sealed class SelectorProbe(ISessionManager sessions, PlaywrightSessionFactory factory, IBrowserProvider browsers, IBlobStore blobs)
{
    public async Task<SelectorReport> ProbeAsync(SelectorSet set, CancellationToken ct)
    {
        var session = await sessions.AcquireAsync(set.Platform, SessionPurpose.Smoke, ct);
        var sw = Stopwatch.StartNew();
        var results = new List<SelectorResult>();
        try
        {
            await using var ctx = await factory.CreateContextAsync(await browsers.GetAsync(ct), session, ct);
            var page = await ctx.NewPageAsync();
            var xhrTasks = set.Selectors.Where(s => s.Value.Kind == "xhr")
                .ToDictionary(s => s.Key, s => page.WaitForResponseAsync(r => r.Url.Contains(s.Value.Xhr!), new() { Timeout = 20_000 }));
            var resp = await page.GotoAsync(set.Smoke.Url, new() { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 45_000 });
            if (BlockDetector.Inspect(resp, await page.ContentAsync()) != BlockSignal.None)
                return SelectorReport.Blocked(set, await ScreenshotAsync(page));

            foreach (var (key, def) in set.Selectors)
                results.Add(def.Kind switch
                {
                    "xhr"  => await EvalXhrAsync(key, def, xhrTasks[key]),
                    "text" => await EvalTextAsync(key, def, page.Locator(def.Css!)),
                    _      => await EvalElementAsync(key, def, page.Locator(def.Css!)),
                });

            var structure = await page.EvaluateAsync<string>(StructureHashScript, set.Smoke.RootSelector);
            return new SelectorReport(set.Platform, set.Version, results, structure, await ScreenshotAsync(page), sw.ElapsedMilliseconds);
        }
        finally { await sessions.ReleaseAsync(session, SessionOutcome.Ok, ct); }
    }
}
```
`StructureHashScript`: percorre o `rootSelector` em profundidade até 6 níveis e produz a sequência `tag[.classe-prefixo][data-attr]` (classes com hash tipo `_3kx9a` são reduzidas ao prefixo antes do `_`/número), devolvendo a lista concatenada. A similaridade é **Jaccard de shingles (n=3)** entre a lista atual e a do snapshot — implementada em `StructureSimilarity.Jaccard(string a, string b)`.

Classificação (`SelectorReport.Status`): `broken` se algum crítico falhou; `degraded` se só opcionais falharam **ou** similaridade < 0,75; `ok` caso contrário; `blocked` se BlockDetector acusou; `error` em exceção (timeout, proxy).

### 4. Snapshot aprovado

`src/ChinaMarket.Scraping.Core/Selectors/snapshots/selectors.{site}.snapshot.json` — `{ "version", "structure": "…", "capturedAt", "approvedBy" }`. Aprovação acontece na tela Operações (botão "Aprovar snapshot atual" após revisão humana do screenshot) que grava o arquivo em `BLOB` (`snapshots/{site}/latest.json`) e em `selector_snapshot` (tabela simples, mesma migration). Em dev, comando `dotnet run --project tools/ChinaMarket.Tools -- snapshot --site shopee` gera o arquivo local.

### 5. Job Hangfire e notificações

`src/ChinaMarket.Web/Jobs/SelectorSmokeJob.cs`
```csharp
public sealed class SelectorSmokeJob(SelectorSetLoader loader, SelectorProbe probe, SnapshotStore snapshots,
    IDbContextFactory<AppDbContext> factory, IEnumerable<INotifier> notifiers, OpsAlertPublisher ops, ILogger<SelectorSmokeJob> log)
{
    [AutomaticRetry(Attempts = 1)] [DisableConcurrentExecution(timeoutInSeconds: 600)]
    public async Task RunAsync(string? onlySite, CancellationToken ct)
    {
        foreach (var set in loader.LoadAll().Where(s => onlySite is null || s.Site == onlySite))
        {
            var report = await probe.ProbeAsync(set, ct);
            var snap = await snapshots.GetAsync(set.Site, ct);
            var sim = snap is null ? (double?)null : StructureSimilarity.Jaccard(snap.Structure, report.Structure);
            var status = report.Classify(sim);
            await using var db = await factory.CreateDbContextAsync(ct);
            db.SelectorChecks.Add(SelectorCheck.From(report, status, sim));
            await db.SaveChangesAsync(ct);

            if (status is "broken" or "degraded" or "blocked")
            {
                var msg = AlertMessage.ForSelectorCheck(set.Site, status, report, sim);
                foreach (var n in notifiers) await n.SendAsync(msg, ct);
                await ops.PublishAsync(new OpsAlert("selectors", set.Site, status, msg.Text, report.ScreenshotUrl), ct);
            }
        }
    }
}
// Program.cs: RecurringJob.AddOrUpdate<SelectorSmokeJob>("selector-smoke", j => j.RunAsync(null, CancellationToken.None), "30 9 * * *"); // 06:30 BRT = 09:30 UTC
```

`src/ChinaMarket.Core/Notifications/INotifier.cs` + `TelegramNotifier` (`https://api.telegram.org/bot{token}/sendPhoto` com `caption` Markdown e o screenshot) + `SlackWebhookNotifier` (Block Kit: header, fields por seletor falho, botão "Abrir Operações"). `NotificationOptions { Telegram: { BotToken, ChatId }, Slack: { WebhookUrl } }`, segredos via cofre (06-06). Ambos com `Microsoft.Extensions.Http.Resilience` (3 tentativas).

`OpsAlertPublisher` publica em Redis canal `ops:alerts`; `OpsAlertBroadcaster` (BackgroundService no Web, mesmo padrão do `OrderProgressBroadcaster`) reenvia a um evento C# que `MainLayout.razor` assina para exibir `Snackbar.Add(msg, Severity.Error, cfg => { cfg.RequireInteraction = true; cfg.Action = "Ver"; cfg.Onclick = _ => Nav.NavigateTo("/ops#selectors") })`.

Mensagem de exemplo (Telegram):
```
🔴 ChinaMarket · SHOPEE · BROKEN (selectors v2026.08.12)
Críticos falhando: product.price (0 elementos), search.xhr (timeout 20s)
Similaridade estrutural: 0.61 (snapshot 2026.08.12)
Ação: revisar seletores → https://ops.chinamarket.local/ops#selectors
```

### 6. Versionamento e CHANGELOG

`src/ChinaMarket.Scraping.Core/Selectors/CHANGELOG.selectors.md`:
```
## SHOPEE 2026.08.12
- product.price: `div.pqTWkA` → `section [class*='price']` (classes ofuscadas mudaram em 11/08)
```
Teste `SelectorVersioningTests`: para cada arquivo, `version` bate com o último cabeçalho do CHANGELOG do site e `updatedAt` ≤ hoje. Workflow CI `selectors-guard.yml`: se o diff do PR toca `selectors.*.json`, exige que `version` mudou e o CHANGELOG tem entrada (script `tools/check-selectors-version.sh`). Opcional: `SCRAPER_SMOKE=1` no workflow `nightly.yml` executando `dotnet test --filter Category=Smoke` com proxies de CI.

### 7. Tela Operações — seção "Seletores"

`Components/Pages/Ops.razor` (`#selectors`): `MudSimpleTable` com site, versão, status (`MudChip` colorido), críticos/opcionais falhos, similaridade (`MudProgressLinear`), último check, botões "Rodar agora" (`BackgroundJob.Enqueue<SelectorSmokeJob>(j => j.RunAsync(site, default))`), "Ver screenshot" (lightbox), "Aprovar snapshot". `ScrapeOpsService.GetSelectorChecksAsync()` projeta o último `selector_check` por plataforma.

## Critérios de aceite (Given/When/Then)

1. **Given** fixture HTML do Shopee com `section [class*='price']` removido, **When** `SelectorProbe.ProbeAsync` roda contra o servidor local, **Then** o report marca `product.price` como falho, `status='broken'` e `critical_failed=1`.
2. **Given** `status='broken'`, **When** `SelectorSmokeJob` executa, **Then** `TelegramNotifier` e `SlackWebhookNotifier` recebem 1 chamada cada (NSubstitute) e `ops:alerts` recebe 1 mensagem com `screenshotUrl`.
3. **Given** snapshot aprovado e página com 30% das classes renomeadas, **When** comparada, **Then** similaridade < 0,75 e `status='degraded'` mesmo com todos os seletores OK.
4. **Given** página idêntica ao snapshot, **When** comparada, **Then** similaridade = 1,0 e nenhum alerta.
5. **Given** resposta 403 na URL de smoke, **When** probe roda, **Then** `status='blocked'`, alerta enviado com texto "bloqueio, não DOM" e `ProxyHealthService.ReportAsync(HardBlock)` chamado.
6. **Given** PR que altera `selectors.aliexpress.json` sem mudar `version`, **When** CI roda, **Then** `selectors-guard` falha.
7. **Given** usuário em `/ops`, **When** alerta chega pelo `OpsAlertBroadcaster`, **Then** Snackbar com `RequireInteraction` aparece e o clique em "Ver" rola até `#selectors`.
8. **Given** `onlySite="RAKUMART"`, **When** "Rodar agora" é clicado, **Then** apenas 1 linha nova em `selector_check` para Rakumart.

## Testes

- `tests/ChinaMarket.ScraperTests/Selectors/SelectorSchemaTests.cs`: os 4 JSON validam contra `selectors.schema.json`; todo seletor usado em C# (`sel["…"]` via regex no código) existe no JSON.
- `tests/ChinaMarket.ScraperTests/Selectors/SelectorProbeTests.cs`: fixtures em `Fixtures/{site}/smoke.html` servidas por `WebApplicationFactory`; casos ok/broken/degraded/blocked.
- `tests/ChinaMarket.UnitTests/Scraping/StructureSimilarityTests.cs`: Jaccard de shingles, normalização de classes ofuscadas.
- `tests/ChinaMarket.UnitTests/Web/SelectorSmokeJobTests.cs`: notificadores mockados, persistência em Testcontainers PostgreSQL, filtro `onlySite`.
- `tests/ChinaMarket.UnitTests/Notifications/TelegramNotifierTests.cs` e `SlackWebhookNotifierTests.cs`: `HttpMessageHandler` fake, payload correto, retry em 5xx.
- `SelectorVersioningTests` (CHANGELOG ↔ version).

## Definition of Done (checklist)

- [ ] 4 arquivos `selectors.*.json` migrados para o esquema versionado com `smoke`, `critical`, `kind`, `expect`; schema JSON + teste
- [ ] Migration `Hardening_SelectorCheck` (tabelas `selector_check`, `selector_snapshot`)
- [ ] `SelectorProbe` + `StructureSimilarity` + snapshots aprovados para os 4 sites (commitados em `snapshots/`)
- [ ] `SelectorSmokeJob` recorrente às 06:30 BRT com `DisableConcurrentExecution`
- [ ] `INotifier` com Telegram e Slack; segredos no cofre; `.env.example` atualizado
- [ ] `OpsAlertPublisher/Broadcaster` + Snackbar persistente no `MainLayout`
- [ ] Seção "Seletores" em `/ops` com rodar agora, screenshot, aprovar snapshot
- [ ] `CHANGELOG.selectors.md` + `selectors-guard.yml` no CI
- [ ] Testes listados verdes; `dotnet test --filter Category!=Smoke` no CI

## Riscos e observações

- **Smoke logado no Shopee** consome 1 página do orçamento diário da conta (06-01) — usar `SessionPurpose.Smoke` com conta dedicada de menor valor.
- **Falso "degraded" por A/B test dos sites**: ML/Shopee servem layouts diferentes por cookie; manter até 3 snapshots aprovados por site e usar a maior similaridade.
- **Horário único**: DOM pode mudar às 10h e os scrapers das 12h quebram. Mitigação: os próprios scrapers registram `selector_miss` por chave em `scrape_run`; se > 50% dos itens de um run falharem no mesmo seletor crítico, publicar o mesmo `OpsAlert` imediatamente (hook barato em `ScraperBase`).
- **Alert fatigue**: deduplicar alertas por (site, status, versão) em 12h (chave Redis `alert:dedupe:…`).
- **Rate limit do Telegram** (20 msg/min por chat) irrelevante no volume esperado; Slack webhook retorna 429 raramente — resiliência HTTP cobre.

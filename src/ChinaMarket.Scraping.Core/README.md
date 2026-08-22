# ChinaMarket.Scraping.Core

Base compartilhada por todos os scrapers (Rakumart, AliExpress e, na fase 02, Mercado Livre/Shopee):
abstrações Playwright, browser pool, seletores externos versionados, anti-bot (throttle, delays,
detecção de bloqueio) e resiliência (retry + circuit breaker por domínio). Fonte de verdade:
`docs/arquitetura.md` §5.1, §5.3, §7 e §9. Registro no worker: `AddChinaMarketScraping(cfg)`
(pré-requisitos: `AddChinaMarketRedis` e `AddChinaMarketTelemetry`).

## Regras de ouro

- **Nenhum seletor em C#**: todos vivem em `Selectors/{site}.selectors.json` (schema em
  `Selectors/SelectorSchema.json`), copiados para o output (`bin/.../Selectors/`) e carregados pelo
  `SelectorRegistry`. Resolução para `ILocator` só via `LocatorExtensions.Locate` (Role/Text/Css).
- **Toda navegação passa por `PageVisit.GotoAsync`**: throttle por domínio → delay humano →
  `page.GotoAsync` → `BlockDetector.Inspect`. `HardBlock`/`Captcha`/`LoginRedirect` lançam
  `BlockedException`; `SuspiciousEmpty` não lança (o scraper tenta o parse e decide).
- **Uso com resiliência**: `await pipelines.For(host).ExecuteAsync(t => visit.GotoAsync(page, url, opts, t), ct);`
  `BlockedException` não entra no retry — abre o circuit breaker (5 em 10 min → pausa 30 min,
  dobrando 30 → 60 → 120 via `DomainCircuitState` no Redis).

## SelectorProbe — validação de hipóteses de seletor (dia 1)

Todo seletor marcado com `"note": "HIPÓTESE — validar dia 1"` precisa ser validado contra o site
real antes de ser considerado estável:

```bash
# instala o Chromium uma vez (host local)
pwsh src/ChinaMarket.Scraping.Core/bin/Debug/net10.0/playwright.ps1 install chromium

# abre a página de busca com browser headed e imprime o count de cada seletor
DOTNET_ENVIRONMENT=Development dotnet run --project tools/SelectorProbe -- rakumart search "fone tws"
```

Saída: uma linha por seletor com `count=N`; exit code `1` se algum seletor `required` tiver
`count == 0`. O resultado é colado no PR que ajusta o JSON e **incrementa `version`**.
Alternativa no CI: testes `[Trait("Category","Smoke")]` (rodam só com `SCRAPER_SMOKE=1`).

## Hooks para testes (forward-compat 01-07)

- `HumanDelay.Scale` (`AsyncLocal<double>`, default `1.0`): escala todos os delays humanos no fluxo
  assíncrono corrente; `0` zera os delays — usar nos testes de scraper para execução rápida sem
  alterar o código de produção.
- `IDomainThrottle`: interface do throttle; os testes podem registrar um `InMemoryThrottle` no lugar
  do `DomainThrottle` (Redis). `PageVisit` depende da interface.
- `ScrapeResiliencePipelines` aceita `retryBaseDelay` opcional no construtor (default 2 s) para
  encurtar o backoff em testes.

## Configuração (appsettings dos workers — ligado no 01-05)

| Seção | Options | Destaques |
|---|---|---|
| `Browser` | `BrowserOptions` | `MaxContexts` (default 4), `DefaultProfile` (`HeadlessNew`), `TraceDir`; perfil `Headed` só em Development |
| `Throttle` | `ThrottleOptions` | token bucket por host no Redis; defaults: rakumart ~1 req/2 s, aliexpress ~1 req/3 s |
| `BlockDetector` | `BlockDetectorOptions` | marcadores de CAPTCHA (`baxia-dialog`, `punish?x5secdata`, `_____tmd_____`, `nc_1_n1z`, …) configuráveis sem deploy |

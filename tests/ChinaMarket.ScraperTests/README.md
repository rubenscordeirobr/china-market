# ChinaMarket.ScraperTests — fixtures, categorias e infraestrutura (spec 01-07)

Testes de scraping **sem internet**: parsers rodam contra fixtures HTML/JSON, os fluxos de browser
usam Chromium real com `RouteAsync`/`RouteFromHARAsync` servindo fixtures locais, e a integração do
worker roda sobre Testcontainers (Postgres/Timescale + RabbitMQ + Redis). Só a categoria `Smoke`
abre sites reais — e é *gated*.

## Layout

```
Fixtures/
├── fixtures.manifest.json      # origem, recordedAt, selectorsVersion, sha256, anonymized por fixture
├── rakumart/                   # HTML/JSON + har/ (replay Playwright)
├── aliexpress/
└── stealth-check.html
Infrastructure/                  # FixtureLoader, HarReplayFixture, RoutedPageFixture (fail-closed),
                                 # PostgresTimescaleFixture, RabbitMqFixture, WorkerHostFactory,
                                 # InMemoryThrottle, coleções xUnit e meta-testes
Smoke/                           # SelectorSmokeTests (SkippableFact), SmokeNavigator, SelectorDriftReport
Integration/                     # SupplierWorkerIntegrationTests (mensagem → consumer → upsert → evento)
Core/ Sessions/ Rakumart/ AliExpress/ Pipeline/ Runs/ Messaging/
```

> **Estado atual**: todas as fixtures são **SINTÉTICAS** (`"synthetic": true` no manifesto) — o
> reconhecimento "dia 1" dos sites (docs/sites/*.md) ainda não aconteceu. Ao gravar as reais com o
> `FixtureRecorder`, substitua os arquivos e as entradas do manifesto.

## Regras das fixtures (validadas pelos meta-testes)

1. **Manifesto**: toda fixture tem entrada em `fixtures.manifest.json` com `sha256` do conteúdo —
   editar a fixture sem atualizar o manifesto falha `FixturesManifestTests`.
2. **Anonimização**: sem cookies, tokens, `csrf`, ids de sessão, e-mails ou dado pessoal de vendedor
   (nome de loja é público e fica; vendedor pessoa física → `Anonymizer` substitui). Regex de
   e-mail/token sobre o conteúdo precisa dar 0.
3. **Tamanho**: HTML ≤ 1,5 MB (`FixtureRecorder --strip` remove scripts de terceiros, styles e
   base64); HAR sem corpos `image/*`/`font/*` e sem headers `Cookie`/`Set-Cookie`/`Authorization`
   (`HarSanityTests`).
4. **Nunca** commitar HAR com requests de login (o `HarPostProcessor` remove essas entries).
5. **Uso**: cada fixture precisa ser referenciada por ≥ 1 teste (`FixturesAreUsedTests`).
6. **Idade**: fixtures com `recordedAt` > 90 dias geram *warning* (`FixtureAgeWarningTests`) — o
   guarda real contra drift é o smoke diário (`.github/workflows/smoke.yml`).
7. **Seletores**: mudar `Selectors/*.selectors.json` exige bump do campo `version`
   (`SelectorsVersionBumpTests`, comparação com `origin/main` quando o git está disponível).

## Gravando fixtures novas

```bash
dotnet run --project tools/FixtureRecorder -- --site rakumart --name product_novo \
  --url "https://www.rakumart.com.br/product/..." --har --html --json-global "__NUXT__" --trace --strip
```

O trace (`test-results/traces/*.zip`, gitignored) abre com `npx playwright show-trace` — é o
artefato do reconhecimento "dia 1" para escolher seletores. Revise o diff (anonimização/LGPD) antes
de commitar.

## Categorias e como rodar

| Categoria | O que cobre | Precisa de |
|---|---|---|
| `Parser` | parsers puros sobre fixtures | nada |
| `ScrapingCore` | seletores, delays, block detector, meta-testes de fixtures | nada |
| `Messaging` | contratos/compatibilidade | nada |
| `Browser` | Chromium + rotas locais/HAR replay | Chromium instalado |
| `Sessions` | SessionManager, proxies, stealth | Docker (Testcontainers) + Chromium |
| `Pipeline`, `Runs` | pipeline/quota/tracker | Docker |
| `Integration` | worker ponta a ponta | Docker (Postgres+RabbitMQ+Redis) |
| `Smoke` | sites REAIS (drift de seletores) | `SCRAPER_SMOKE=1` (cron diário, nunca em PR) |

```bash
dotnet test tests/ChinaMarket.ScraperTests --filter "Category!=Smoke"     # suíte padrão (offline)
dotnet test tests/ChinaMarket.ScraperTests --filter Category=Integration
SCRAPER_SMOKE=1 dotnet test tests/ChinaMarket.ScraperTests --filter Category=Smoke
```

Sem `SCRAPER_SMOKE=1` os smoke aparecem como **Skipped** (SkippableFact) — nunca `Passed`.
Nos testes de browser use `HumanDelay.Scale = 0` (AsyncLocal) para zerar os delays humanos.

O relatório de drift (`test-results/drift-{site}-{page}.md` + screenshot) é gerado pelo smoke e
subido como artefato no CI; a fase 06 reutiliza `SmokeNavigator`/`SelectorDriftReport` no job
Hangfire `SelectorSmokeJob` com alerta.

# ChinaMarket — Plataforma de Arbitragem China → Brasil

Plataforma interna de arbitragem China → Brasil: scraping de fornecedores (Rakumart/AliExpress) e
marketplaces (Mercado Livre/Shopee), motor de match com IA e bot de compra com aprovação humana.
C# (.NET 10), Blazor Interactive Server + MudBlazor, EF Core/PostgreSQL 17 e Playwright.

Fonte de verdade arquitetural: [docs/arquitetura.md](docs/arquitetura.md) (v1.2).

## Pré-requisitos

- .NET SDK **10.0.1xx** ou superior (fixado em [global.json](global.json) com `rollForward: latestFeature`)
- Docker (Compose v2) para a infraestrutura local — postgres, redis, rabbitmq, seq

## Como rodar

```bash
./scripts/dev-up.sh                    # cria .env (se faltar) e sobe a infra
# ou manualmente:
docker compose --profile infra up -d   # postgres + redis + rabbitmq + seq (spec 00-02)
dotnet build
dotnet test
```

URLs de dev: Web `http://localhost:8080` · Hangfire `/hangfire` · RabbitMQ `http://localhost:15672` · Seq `http://localhost:8081`.

> **Produção:** Blazor Interactive Server mantém estado por circuito (SignalR). Rode com **1 réplica**
> ou com **sticky session** no balanceador (arquitetura §7).

## Infraestrutura local (Docker Compose)

O [docker-compose.yml](docker-compose.yml) usa três perfis:

| Perfil | Serviços | Comando |
|---|---|---|
| `infra` | postgres, redis, rabbitmq, seq | `docker compose --profile infra up -d` |
| `app` | web (espera a infra ficar `healthy`) | `docker compose --profile app up -d` |
| `workers` | worker-supplier, worker-marketplace, worker-purchase | `docker compose --profile workers up -d` |

Todos os serviços de infra têm healthcheck; `web` e workers usam `depends_on: condition: service_healthy`.
Volumes persistentes: `pgdata`, `redisdata`, `mqdata`, `seqdata`, `dpkeys` (anel de chaves do Data
Protection compartilhado entre Web e Workers) e `evidence` (screenshots/HTML dos workers).

### Portas e URLs

| Serviço | Porta host (variável `.env`) | URL |
|---|---|---|
| Web (Blazor) | `8080` (`WEB_PORT`) | http://localhost:8080 · Hangfire em `/hangfire` |
| PostgreSQL 17 | `5432` (`POSTGRES_PORT`) | `Host=localhost;Port=5432` |
| Redis 7 | `6379` (`REDIS_PORT`) | `localhost:6379` |
| RabbitMQ (AMQP) | `5672` (`RABBITMQ_PORT`) | — |
| RabbitMQ (painel) | `15672` (`RABBITMQ_MGMT_PORT`) | http://localhost:15672 |
| Seq (UI) | `8081` (`SEQ_UI_PORT`) | http://localhost:8081 |
| Seq (ingestão/OTLP) | `5341` (`SEQ_INGEST_PORT`) | http://localhost:5341 (`/ingest/otlp` para OTel) |

### Decisão: imagem `timescale/timescaledb-ha:pg17` para o Postgres

Usamos **`timescale/timescaledb-ha:pg17`** porque já inclui **TimescaleDB + pgvector** (e PostGIS),
mantida pela Timescale — a alternativa `pgvector/pgvector:pg17` exigiria compilar/instalar o Timescale
por conta própria. Particularidades da imagem `-ha`: roda como usuário `postgres` (uid 1000) e o
diretório de dados é `/home/postgres/pgdata/data` (por isso o `PGDATA` explícito no compose). É uma
imagem grande (~1,5 GB). Os testes de integração usam a **mesma imagem** via Testcontainers
(`tests/ChinaMarket.UnitTests/Fixtures/PostgresFixture.cs`), garantindo paridade dev/teste/prod.

O init script [infra/postgres/init/01-extensions.sql](infra/postgres/init/01-extensions.sql) roda só na
primeira inicialização do volume: cria as extensões `vector`, `timescaledb`, `pgcrypto` e o banco
`chinamarket_hangfire` (isola as tabelas de job do schema de domínio).

### Decisão: fila `purchase` clássica com prioridade; filas de scrape quorum

No RabbitMQ, **quorum queues não suportam prioridade de mensagem** (`x-max-priority`). Por isso a fila
`purchase` é **clássica com `x-max-priority=10`** (comandos de compra passam na frente — spec 00-06) e
as filas `scrape.supplier`/`scrape.marketplace` são **quorum**. A topologia é definida em um único
lugar: `src/ChinaMarket.Core/Messaging/MassTransitExtensions.cs`.

### Segredos

Copie `.env.example` para `.env` (gitignored) e revise as senhas — `scripts/dev-up.sh` faz a cópia
automaticamente na primeira execução. Nunca coloque segredos em `appsettings*.json`; em dev fora do
Docker use `dotnet user-secrets`. Para rodar o Web contra a infra do compose
(`dotnet run --project src/ChinaMarket.Web`), configure os secrets com os valores do seu `.env`:

```bash
dotnet user-secrets set "ConnectionStrings:Postgres" \
  "Host=localhost;Port=5432;Database=chinamarket;Username=chinamarket;Password=<senha do .env>;Include Error Detail=true" \
  --project src/ChinaMarket.Web
dotnet user-secrets set "ConnectionStrings:Hangfire" \
  "Host=localhost;Port=5432;Database=chinamarket_hangfire;Username=chinamarket;Password=<senha do .env>" \
  --project src/ChinaMarket.Web
dotnet user-secrets set "RabbitMq:Username" "<usuário do .env>" --project src/ChinaMarket.Web
dotnet user-secrets set "RabbitMq:Password" "<senha do .env>" --project src/ChinaMarket.Web
dotnet user-secrets list --project src/ChinaMarket.Web   # confere sem expor no shell history
```

Os secrets só são carregados com `ASPNETCORE_ENVIRONMENT=Development` (perfil `http` do
`launchSettings.json`) e ficam fora do repositório, em `%APPDATA%\Microsoft\UserSecrets`.

### Imagens da aplicação

```bash
docker compose build web worker-supplier worker-marketplace worker-purchase
```

- `src/ChinaMarket.Web/Dockerfile`: multi-stage `sdk:10.0` → `aspnet:10.0`, cache de NuGet via
  `--mount=type=cache`.
- `src/Worker.Dockerfile`: um Dockerfile parametrizado (`ARG WORKER=Supplier|Marketplace|Purchase`);
  runtime `mcr.microsoft.com/playwright/dotnet:v1.49.0-jammy` — a tag **deve** ser idêntica à versão de
  `Microsoft.Playwright` no [Directory.Packages.props](Directory.Packages.props) (hoje `1.49.0`),
  senão o Playwright falha em runtime com "Executable doesn't exist".
- Workers rodam com `shm_size: 1gb` (evita crash do Chromium) e usuário não-root `chinamarket`.
- `worker-purchase` fica fixo em **1 réplica** (`prefetch=1`, arquitetura §7).

## Observabilidade

Logs, traces e métricas são configurados em um único lugar —
`src/ChinaMarket.Core/Observability/ObservabilityExtensions.cs` (spec 00-07) — e usados pelo Web e
pelos três workers.

- **Logs (Serilog → console + Seq):** UI do Seq em http://localhost:8081 (ingestão em
  http://localhost:5341). Todo evento carrega `Application`, `MachineName` e `EnvironmentName`;
  filtre por `Application = 'ChinaMarket.Web'` (ou `ChinaMarket.Worker.*`) na busca do Seq.
- **Traces e métricas (OpenTelemetry):** exportados via OTLP quando `OTEL_EXPORTER_OTLP_ENDPOINT`
  está definido — o compose já aponta para `http://seq:5341/ingest/otlp` (protocolo `http/protobuf`).
  Para ver traces: Seq → aba *Traces* (eventos e spans compartilham o `TraceId`; a propagação
  Web → RabbitMQ → Worker vem da source `MassTransit`). Rodando fora do Docker, exporte
  `OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5341/ingest/otlp` e
  `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` antes do `dotnet run`.
- **Métricas nomeadas** (`ChinaMarketMetrics`, meter `ChinaMarket`): `chinamarket.scrape.pages`,
  `.scrape.blocks`, `.scrape.captchas`, `.scrape.page_time`, `.purchase.step_duration`,
  `.purchase.outcomes`, `.match.verdicts`, `.llm.tokens`. As taxas da arquitetura
  (`scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `avg_page_time`) são derivadas
  desses contadores no backend; a fórmula está na descrição de cada instrumento. Inspeção local:
  `dotnet-counters monitor --counters ChinaMarket -p <pid>`.
- **Health checks:** Web expõe `/health` (todos os checks, JSON), `/health/ready` (postgres, redis,
  rabbitmq, hangfire e o bus MassTransit) e `/health/live` (só o processo) — anônimos. Os workers não
  expõem HTTP: um `IHealthCheckPublisher` loga o resultado a cada 60 s (evento `Health check:` no Seq).
- **CI/CD:** `.github/workflows/ci.yml` (build → testes com serviços Postgres/Redis/RabbitMQ →
  checagens arquiteturais → docker build das 4 imagens) e `.github/workflows/release.yml`
  (push das imagens para `ghcr.io` em tags `v*.*.*`); Dependabot agrupa EF/Npgsql e OpenTelemetry.

## Estrutura da solução

```
ChinaMarket.slnx
├── src/
│   ├── ChinaMarket.Core/               # Entidades EF, AppDbContext, mensagens da fila (única dependência compartilhada)
│   ├── ChinaMarket.Web/                # Blazor Web App (Interactive Server): Components/, Services/, Hubs/, Hangfire
│   ├── ChinaMarket.Matching/           # Motor de match IA (normalização, embeddings, LLM)
│   ├── ChinaMarket.Scraping.Core/      # Playwright, SessionManager, AntiBot, BlockDetector
│   ├── ChinaMarket.Worker.Supplier/    # Rakumart + AliExpress
│   ├── ChinaMarket.Worker.Marketplace/ # Mercado Livre + Shopee
│   └── ChinaMarket.Worker.Purchase/    # Bot de compra (nunca paga sozinho)
└── tests/
    ├── ChinaMarket.UnitTests/
    └── ChinaMarket.ScraperTests/
```

Versões de pacote NuGet vivem em um só lugar: [Directory.Packages.props](Directory.Packages.props)
(Central Package Management) — nenhum `.csproj` declara `Version`.

## Planejamento (docs, specs e agentes)

| Pasta | Conteúdo |
|---|---|
| `docs/arquitetura.md` | Documento de arquitetura: diagramas, modelo de dados, motor de match IA, pipeline de compra, anti-bot, MudBlazor, roadmap, ADRs |
| `.claude/agents/` | 8 agentes do Claude Code especializados por área (orquestrador, core/EF, Blazor UI, scraper, match IA, bot de compra, infra, QA) |
| `specs/` | 55 specs de implementação em 7 fases numeradas (`00-Fundacao` … `06-Hardening`) |

### Como usar com o Claude Code

```bash
claude
> use o agente chinamarket-orchestrator para executar a fase specs/00-Fundacao
```

O orquestrador lê cada spec na ordem, verifica `Depende de`, delega ao agente especialista e aciona o
`qa-reviewer` para validar o Definition of Done.

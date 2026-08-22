# 02 — Docker Compose de infraestrutura e Dockerfiles

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | devops-infra |
| Depende de | 00-01 |
| Estimativa | 1d |
| Status | done |

## Objetivo

Subir com um único comando toda a infraestrutura de dados do ChinaMarket (PostgreSQL 17 com pgvector + TimescaleDB, Redis, RabbitMQ com painel de gerência, Seq) via `docker-compose.yml` com perfis `infra`, `app` e `workers`, healthchecks em todos os serviços, volumes persistentes, `.env.example` documentado, e Dockerfiles multi-stage para o Web (`aspnet:10.0`) e para os 3 Workers (imagem oficial Playwright .NET).

## Contexto (trechos da arquitetura relevantes)

- §1 *Infraestrutura de Dados*: PostgreSQL 17 + pgvector + TimescaleDB; Redis (cache, câmbio, locks, rate-limit); RabbitMQ (filas `scrape.supplier`, `scrape.marketplace`, `match`, `purchase`); Seq para logs (§7).
- §7: "Containers: Docker Compose para dev; produção em VPS 4 vCPU/8 GB"; "Workers Playwright em imagem `mcr.microsoft.com/playwright/dotnet:v1.4x-jammy`"; "Blazor Server exige sticky session se houver mais de uma réplica (inicialmente 1 réplica basta)".
- §7: "Segredos: nunca em `appsettings`"; backups `pg_dump` diário; retenção de `price_history` com compressão Timescale.
- Agente `devops-infra`: imagem `timescale/timescaledb-ha:pg17` (já inclui pgvector); perfis `infra`/`app`/`workers`; `depends_on: condition: service_healthy`.

## Escopo — dentro / fora

**Dentro**
- `docker-compose.yml` (raiz) com os 4 serviços de infra + `web` + 3 workers.
- `infra/postgres/init/01-extensions.sql` (cria extensões e banco do Hangfire).
- `.env.example`, `.dockerignore`, `src/ChinaMarket.Web/Dockerfile`, `src/ChinaMarket.Worker.*/Dockerfile` (um Dockerfile parametrizado por `ARG WORKER`).
- Script `scripts/dev-up.sh` e seção no README.

**Fora**
- Migrations do EF (00-03); configuração real de Serilog/OTel (00-07); proxies residenciais e CAPTCHA (fase 06); Object Storage (MinIO entra na fase 05 quando houver screenshots).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Decisão de imagem do Postgres

Usar **`timescale/timescaledb-ha:pg17`**: inclui TimescaleDB + pgvector + PostGIS, mantida pela Timescale. Alternativa `pgvector/pgvector:pg17` exigiria compilar Timescale. Documentar no README. Observação: a imagem `-ha` roda como usuário `postgres` (uid 1000) e o diretório de dados é `/home/postgres/pgdata/data` — configurar `PGDATA` explicitamente.

### 2. `docker-compose.yml`

```yaml
name: chinamarket

x-dotnet-env: &dotnet-env
  ASPNETCORE_ENVIRONMENT: ${ASPNETCORE_ENVIRONMENT:-Development}
  DOTNET_ENVIRONMENT: ${ASPNETCORE_ENVIRONMENT:-Development}
  ConnectionStrings__Postgres: "Host=postgres;Port=5432;Database=${POSTGRES_DB};Username=${POSTGRES_USER};Password=${POSTGRES_PASSWORD};Include Error Detail=true"
  ConnectionStrings__Hangfire: "Host=postgres;Port=5432;Database=${HANGFIRE_DB};Username=${POSTGRES_USER};Password=${POSTGRES_PASSWORD}"
  ConnectionStrings__Redis: "redis:6379,abortConnect=false"
  RabbitMq__Host: rabbitmq
  RabbitMq__VirtualHost: /
  RabbitMq__Username: ${RABBITMQ_USER}
  RabbitMq__Password: ${RABBITMQ_PASSWORD}
  Serilog__WriteTo__1__Args__serverUrl: http://seq:5341
  OTEL_EXPORTER_OTLP_ENDPOINT: http://seq:5341/ingest/otlp
  OTEL_EXPORTER_OTLP_PROTOCOL: http/protobuf
  TZ: America/Sao_Paulo

services:
  postgres:
    image: timescale/timescaledb-ha:pg17
    profiles: ["infra"]
    environment:
      POSTGRES_USER: ${POSTGRES_USER}
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD}
      POSTGRES_DB: ${POSTGRES_DB}
      PGDATA: /home/postgres/pgdata/data
      TZ: America/Sao_Paulo
    command: >
      postgres -c shared_preload_libraries=timescaledb
               -c max_connections=200
               -c timezone=America/Sao_Paulo
    ports: ["${POSTGRES_PORT:-5432}:5432"]
    volumes:
      - pgdata:/home/postgres/pgdata/data
      - ./infra/postgres/init:/docker-entrypoint-initdb.d:ro
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U ${POSTGRES_USER} -d ${POSTGRES_DB}"]
      interval: 5s
      timeout: 3s
      retries: 20
    restart: unless-stopped

  redis:
    image: redis:7-alpine
    profiles: ["infra"]
    command: redis-server --appendonly yes --maxmemory 256mb --maxmemory-policy allkeys-lru
    ports: ["${REDIS_PORT:-6379}:6379"]
    volumes: [redisdata:/data]
    healthcheck:
      test: ["CMD", "redis-cli", "ping"]
      interval: 5s
      timeout: 3s
      retries: 10
    restart: unless-stopped

  rabbitmq:
    image: rabbitmq:3.13-management-alpine
    profiles: ["infra"]
    hostname: chinamarket-mq
    environment:
      RABBITMQ_DEFAULT_USER: ${RABBITMQ_USER}
      RABBITMQ_DEFAULT_PASS: ${RABBITMQ_PASSWORD}
    ports:
      - "${RABBITMQ_PORT:-5672}:5672"
      - "${RABBITMQ_MGMT_PORT:-15672}:15672"
    volumes: [mqdata:/var/lib/rabbitmq]
    healthcheck:
      test: ["CMD", "rabbitmq-diagnostics", "-q", "check_port_connectivity"]
      interval: 10s
      timeout: 5s
      retries: 10
    restart: unless-stopped

  seq:
    image: datalust/seq:2024.3
    profiles: ["infra"]
    environment:
      ACCEPT_EULA: "Y"
      SEQ_FIRSTRUN_ADMINPASSWORDHASH: ${SEQ_ADMIN_PASSWORD_HASH:-}
    ports:
      - "${SEQ_UI_PORT:-8081}:80"
      - "${SEQ_INGEST_PORT:-5341}:5341"
    volumes: [seqdata:/data]
    healthcheck:
      test: ["CMD", "curl", "-fsS", "http://localhost/health"]
      interval: 10s
      timeout: 5s
      retries: 10
    restart: unless-stopped

  web:
    build:
      context: .
      dockerfile: src/ChinaMarket.Web/Dockerfile
    image: chinamarket/web:${IMAGE_TAG:-dev}
    profiles: ["app"]
    environment:
      <<: *dotnet-env
      ASPNETCORE_URLS: http://+:8080
      Admin__Email: ${ADMIN_EMAIL}
      Admin__Password: ${ADMIN_PASSWORD}
    ports: ["${WEB_PORT:-8080}:8080"]
    volumes: [dpkeys:/root/.aspnet/DataProtection-Keys]
    depends_on:
      postgres:  { condition: service_healthy }
      redis:     { condition: service_healthy }
      rabbitmq:  { condition: service_healthy }
      seq:       { condition: service_started }
    healthcheck:
      test: ["CMD", "curl", "-fsS", "http://localhost:8080/health"]
      interval: 15s
      timeout: 5s
      retries: 5
      start_period: 30s
    restart: unless-stopped

  worker-supplier:
    build: { context: ., dockerfile: src/Worker.Dockerfile, args: { WORKER: Supplier } }
    image: chinamarket/worker-supplier:${IMAGE_TAG:-dev}
    profiles: ["workers"]
    environment: { <<: *dotnet-env }
    volumes: [dpkeys:/root/.aspnet/DataProtection-Keys, evidence:/app/evidence]
    depends_on:
      postgres: { condition: service_healthy }
      redis:    { condition: service_healthy }
      rabbitmq: { condition: service_healthy }
    shm_size: 1gb
    restart: unless-stopped

  worker-marketplace:
    build: { context: ., dockerfile: src/Worker.Dockerfile, args: { WORKER: Marketplace } }
    image: chinamarket/worker-marketplace:${IMAGE_TAG:-dev}
    profiles: ["workers"]
    environment: { <<: *dotnet-env }
    volumes: [dpkeys:/root/.aspnet/DataProtection-Keys, evidence:/app/evidence]
    depends_on:
      postgres: { condition: service_healthy }
      redis:    { condition: service_healthy }
      rabbitmq: { condition: service_healthy }
    shm_size: 1gb
    restart: unless-stopped

  worker-purchase:
    build: { context: ., dockerfile: src/Worker.Dockerfile, args: { WORKER: Purchase } }
    image: chinamarket/worker-purchase:${IMAGE_TAG:-dev}
    profiles: ["workers"]
    environment: { <<: *dotnet-env }
    volumes: [dpkeys:/root/.aspnet/DataProtection-Keys, evidence:/app/evidence]
    depends_on:
      postgres: { condition: service_healthy }
      redis:    { condition: service_healthy }
      rabbitmq: { condition: service_healthy }
    shm_size: 1gb
    deploy: { replicas: 1 }
    restart: unless-stopped

volumes:
  pgdata:
  redisdata:
  mqdata:
  seqdata:
  dpkeys:
  evidence:
```

> `dpkeys` compartilhado: Web e Workers precisam do **mesmo anel de chaves** do Data Protection para que o `storage_state` criptografado pelo worker seja legível (§5.3 `IDataProtector`). `shm_size: 1gb` evita crash do Chromium.

### 3. `infra/postgres/init/01-extensions.sql`

```sql
-- Executado apenas na primeira inicialização do volume
CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS timescaledb;
CREATE EXTENSION IF NOT EXISTS pgcrypto;      -- gen_random_uuid()

-- Banco separado para o Hangfire (isola tabelas de job do schema de domínio)
SELECT 'CREATE DATABASE chinamarket_hangfire OWNER ' || current_user
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'chinamarket_hangfire')\gexec
```

As extensões também são declaradas na migration EF (`HasPostgresExtension`) para ambientes onde o init script não roda (Testcontainers).

### 4. `.env.example`

```dotenv
# ---- Infra ----
POSTGRES_USER=chinamarket
POSTGRES_PASSWORD=change-me-postgres
POSTGRES_DB=chinamarket
HANGFIRE_DB=chinamarket_hangfire
POSTGRES_PORT=5432
REDIS_PORT=6379
RABBITMQ_USER=chinamarket
RABBITMQ_PASSWORD=change-me-rabbit
RABBITMQ_PORT=5672
RABBITMQ_MGMT_PORT=15672
SEQ_UI_PORT=8081
SEQ_INGEST_PORT=5341
# gere com: docker run --rm datalust/seq config hash
SEQ_ADMIN_PASSWORD_HASH=

# ---- App ----
ASPNETCORE_ENVIRONMENT=Development
WEB_PORT=8080
IMAGE_TAG=dev
ADMIN_EMAIL=admin@chinamarket.local
ADMIN_PASSWORD=Change-Me-123!

# ---- Externos (fases seguintes) ----
OPENAI_API_KEY=
AWESOMEAPI_TOKEN=
```

`.env` entra no `.gitignore` (00-01). Em dev fora do Docker, usar `dotnet user-secrets set "ConnectionStrings:Postgres" "..."`.

### 5. `src/ChinaMarket.Web/Dockerfile`

```dockerfile
# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ChinaMarket.slnx ./
COPY src/ChinaMarket.Core/ChinaMarket.Core.csproj           src/ChinaMarket.Core/
COPY src/ChinaMarket.Matching/ChinaMarket.Matching.csproj   src/ChinaMarket.Matching/
COPY src/ChinaMarket.Web/ChinaMarket.Web.csproj             src/ChinaMarket.Web/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/ChinaMarket.Web/ChinaMarket.Web.csproj
COPY src/ src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish src/ChinaMarket.Web/ChinaMarket.Web.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl tzdata && rm -rf /var/lib/apt/lists/*
ENV TZ=America/Sao_Paulo ASPNETCORE_URLS=http://+:8080 DOTNET_gcServer=0
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENTRYPOINT ["dotnet", "ChinaMarket.Web.dll"]
```

### 6. `src/Worker.Dockerfile` (um para os 3 workers)

```dockerfile
# syntax=docker/dockerfile:1.7
ARG WORKER=Supplier
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG WORKER
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ChinaMarket.slnx ./
COPY src/ChinaMarket.Core/ChinaMarket.Core.csproj                   src/ChinaMarket.Core/
COPY src/ChinaMarket.Matching/ChinaMarket.Matching.csproj           src/ChinaMarket.Matching/
COPY src/ChinaMarket.Scraping.Core/ChinaMarket.Scraping.Core.csproj src/ChinaMarket.Scraping.Core/
COPY src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj src/ChinaMarket.Worker.${WORKER}/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj
COPY src/ src/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish src/ChinaMarket.Worker.${WORKER}/ChinaMarket.Worker.${WORKER}.csproj -c Release -o /app/publish --no-restore

# Imagem oficial com Chromium/Firefox/WebKit + deps do SO; versão DEVE casar com Microsoft.Playwright no CPM
FROM mcr.microsoft.com/playwright/dotnet:v1.49.0-jammy AS runtime
ARG WORKER
ENV TZ=America/Sao_Paulo DOTNET_ENVIRONMENT=Production PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /app/evidence && useradd -m -u 10001 chinamarket && chown -R chinamarket /app
USER chinamarket
ENV WORKER_DLL=ChinaMarket.Worker.${WORKER}.dll
ENTRYPOINT ["sh", "-c", "dotnet $WORKER_DLL"]
```

### 7. `.dockerignore`

```
**/bin/
**/obj/
**/.vs/
**/node_modules/
.git/
.env
tests/
docs/
specs/
```

### 8. `scripts/dev-up.sh`

```bash
#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[ -f .env ] || { cp .env.example .env; echo ">> .env criado a partir de .env.example — revise as senhas"; }
docker compose --profile infra up -d
docker compose ps
echo "RabbitMQ: http://localhost:${RABBITMQ_MGMT_PORT:-15672}  Seq: http://localhost:${SEQ_UI_PORT:-8081}"
```

## Critérios de aceite (Given/When/Then)

1. **Given** `.env` preenchido, **When** `docker compose --profile infra up -d` e aguardar 60 s, **Then** `docker compose ps` mostra os 4 serviços com estado `healthy`.
2. **Given** postgres healthy, **When** `psql -c "SELECT extname FROM pg_extension"`, **Then** contém `vector` e `timescaledb`; **And** banco `chinamarket_hangfire` existe.
3. **Given** `docker compose down` e novo `up`, **When** consultado o banco, **Then** dados persistem (volume `pgdata`).
4. **Given** solução do 00-01, **When** `docker compose build web worker-supplier worker-marketplace worker-purchase`, **Then** 4 imagens geradas sem erro.
5. **Given** imagem `chinamarket/worker-purchase`, **When** `docker run --rm --entrypoint sh chinamarket/worker-purchase -c "ls /ms-playwright"`, **Then** lista `chromium-*`.
6. **Given** `--profile app` sem infra no ar, **When** `docker compose --profile app up`, **Then** o compose sobe primeiro as dependências e só inicia `web` após `healthy`.
7. **Given** `git status`, **Then** `.env` não aparece como arquivo rastreável.

## Testes

- Teste de fumaça de infra em CI (00-07): job que roda `docker compose --profile infra up -d --wait` e `docker compose ps --format json | jq '.[].Health'` esperando `healthy` em todos.
- Testes de integração (fases seguintes) usam Testcontainers com a **mesma imagem** `timescale/timescaledb-ha:pg17`: criar `tests/ChinaMarket.UnitTests/Fixtures/PostgresFixture.cs`:

```csharp
using Testcontainers.PostgreSql;
using Xunit;

namespace ChinaMarket.UnitTests.Fixtures;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder()
        .WithImage("timescale/timescaledb-ha:pg17")
        .WithDatabase("chinamarket_test")
        .WithUsername("test")
        .WithPassword("test")
        .WithCommand("-c", "shared_preload_libraries=timescaledb")
        .Build();

    public string ConnectionString => Container.GetConnectionString();
    public Task InitializeAsync() => Container.StartAsync();
    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

[CollectionDefinition(nameof(PostgresCollection))]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;
```

## Definition of Done (checklist)

- [ ] `docker-compose.yml` com perfis `infra`, `app`, `workers`; healthcheck em todos os serviços de infra e no `web`
- [ ] `infra/postgres/init/01-extensions.sql` cria `vector`, `timescaledb`, `pgcrypto` e banco Hangfire
- [ ] `.env.example` completo; `.env` ignorado pelo git
- [ ] `src/ChinaMarket.Web/Dockerfile` e `src/Worker.Dockerfile` construindo com cache de NuGet
- [ ] Versão da imagem Playwright idêntica à versão do pacote `Microsoft.Playwright` no CPM (1.49.0)
- [ ] Volume `dpkeys` compartilhado entre web e workers; `shm_size` nos workers
- [ ] `scripts/dev-up.sh` executável; README atualizado com portas e URLs
- [ ] `PostgresFixture` criado em `tests/ChinaMarket.UnitTests/Fixtures/`

## Riscos e observações

- **Imagem `timescaledb-ha`** é grande (~1,5 GB) e roda como uid 1000; em hosts com volume bind, ajustar permissões. Se virar problema, trocar por `pgvector/pgvector:pg17` + apt do Timescale, documentando.
- **Sincronismo Playwright**: se `Microsoft.Playwright` subir no CPM sem subir a tag da imagem, o worker falha em runtime ("Executable doesn't exist"). O CI (00-07) deve comparar as duas versões com um `grep`.
- **Seq OTLP**: Seq aceita OTLP HTTP em `/ingest/otlp` a partir da 2024.1; usado como backend único de logs+traces para dev. Grafana/Tempo podem entrar na fase 06.
- **Produção**: 1 réplica do `web` (Blazor Server, circuito stateful). Workers escalam por réplica, exceto `worker-purchase` (1 réplica, `prefetch=1`, §7).
- Antes de `docker compose up` em ambiente de produção, substituir `restart: unless-stopped` por orquestração com logs centralizados e backups `pg_dump` agendados (fase 06).

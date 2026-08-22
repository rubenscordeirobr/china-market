# 09 — Deploy em produção: VPS, Compose de produção, TLS, backups e runbook

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | devops-infra |
| Depende de | 00-02 (Compose dev), 00-07 (CI/imagens), 06-04 (perfil novnc), 06-05 (perfil observability), 06-06 (SOPS/segredos, migrator), 06-08 (limites de recursos) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Colocar o ChinaMarket em produção numa VPS única (Hetzner CX42 ou Contabo VPS M, Ubuntu 24.04) com `docker-compose.prod.yml` versionado: **Caddy** como proxy reverso com TLS automático (Let's Encrypt), WebSocket e *sticky session* preparada para Blazor Server, allowlist de IP, imagens vindas do GHCR por tag, migrations aplicadas por job dedicado, **backups `pg_dump` diários** com envio a object storage e **restore testado automaticamente** toda semana, runbook operacional para os incidentes previstos (banimento, DOM quebrado, fila travada, circuito aberto, perda de segredo) e checklist de go-live.

## Contexto (trechos da arquitetura relevantes)

- §7: "Docker Compose para dev; produção em VPS (Hetzner/Contabo, 4 vCPU/8 GB); Blazor Server exige sticky session se houver mais de uma réplica (inicialmente 1 réplica basta). Workers Playwright em imagem `mcr.microsoft.com/playwright/dotnet:v1.4x-jammy`"; "Backups: pg_dump diário"; "CI/CD: GitHub Actions — … publish de imagens".
- §1: Web hospeda SignalR Hub e Hangfire; Workers compartilham banco e fila; Redis para cache/locks/Pub/Sub.
- §4.3/§9: banimento, DOM quebrado e fila travada são os riscos operacionais centrais; 06-02/06-03 criam as ferramentas (circuito, smoke) que o runbook usa.
- Agente `devops-infra`: "Compose com perfis `infra`, `app`, `workers`; healthchecks em todos; `depends_on: condition: service_healthy`"; "Blazor Server em produção: 1 réplica ou sticky session; documente no README".

## Escopo — dentro / fora

**Dentro**
- Provisionamento da VPS (script `ops/vps/bootstrap.sh`: usuário, UFW, fail2ban, Docker, swap, unattended-upgrades, chave age).
- `docker-compose.prod.yml` (override do base): Caddy, web, 3 workers, postgres, redis, rabbitmq, seq, `migrator`, `backup`; perfis `novnc` e `observability` opcionais; `deploy.resources.limits`.
- `ops/caddy/Caddyfile` com TLS, `/vnc/*`, `/hangfire` restrito, cookie de afinidade (`lb_policy cookie`) pronto para 2 réplicas.
- Deploy via GitHub Actions `deploy.yml` (SSH + `docker compose pull && up -d`), tag semântica, rollback.
- Backups: `ops/backup/backup.sh` (pg_dump custom format + Redis RDB + `secrets/` cifrado) → rclone para B2/Hetzner Object Storage; `restore-test.sh` semanal em container efêmero com verificação de contagem.
- `docs/runbook.md` e `docs/go-live-checklist.md`.

**Fora**
- Kubernetes; multi-região; alta disponibilidade do Postgres (documentar caminho: Patroni/managed DB quando justificar).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Bootstrap da VPS

`ops/vps/bootstrap.sh` (idempotente, executado como root uma vez):
```bash
#!/usr/bin/env bash
set -euo pipefail
adduser --disabled-password --gecos "" chinamarket && usermod -aG sudo,docker chinamarket || true
install -d -m 700 /home/chinamarket/.ssh && cp /root/.ssh/authorized_keys /home/chinamarket/.ssh/ && chown -R chinamarket: /home/chinamarket/.ssh
sed -i 's/^#\?PasswordAuthentication.*/PasswordAuthentication no/; s/^#\?PermitRootLogin.*/PermitRootLogin no/' /etc/ssh/sshd_config && systemctl restart ssh
apt-get update && apt-get install -y ufw fail2ban unattended-upgrades curl jq rclone age
ufw default deny incoming && ufw allow 22/tcp && ufw allow 80/tcp && ufw allow 443/tcp && ufw --force enable
curl -fsSL https://get.docker.com | sh
fallocate -l 4G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile && echo '/swapfile none swap sw 0 0' >> /etc/fstab
install -d -m 700 -o chinamarket /etc/chinamarket && echo "Coloque a chave age do servidor em /etc/chinamarket/age.key (chmod 400)"
```
Dimensionamento: CX42 (8 vCPU, 16 GB, 160 GB) ≈ € 19/mês recomendado com observabilidade; CX32 (4/8/80) é o mínimo de §7 sem o perfil `observability` local.

### 2. Compose de produção

`docker-compose.prod.yml` (usado com `docker compose -f docker-compose.yml -f docker-compose.prod.yml`):
```yaml
x-app-env: &app-env
  ASPNETCORE_ENVIRONMENT: Production
  DOTNET_gcServer: "0"
  Secrets__Provider: Sops
  Secrets__SopsFile: /run/config/prod.enc.yaml
  SOPS_AGE_KEY_FILE: /run/secrets/age_key
  Otel__Endpoint: http://otel-collector:4317
x-app-common: &app-common
  restart: unless-stopped
  env_file: [.env.prod]                     # só valores não sensíveis (TAG, DOMAIN, TZ)
  secrets: [age_key]
  volumes: ["./secrets/prod.enc.yaml:/run/config/prod.enc.yaml:ro"]
  logging: { driver: json-file, options: { max-size: "20m", max-file: "5" } }

services:
  caddy:
    image: caddy:2.8-alpine
    restart: unless-stopped
    ports: ["80:80", "443:443"]
    volumes: ["./ops/caddy/Caddyfile:/etc/caddy/Caddyfile:ro", "caddy-data:/data", "caddy-config:/config"]
    environment: { DOMAIN: "${DOMAIN}", ALLOWLIST: "${ALLOWLIST:-0.0.0.0/0}" }
    depends_on: { web: { condition: service_healthy } }

  web:
    <<: *app-common
    image: ghcr.io/chinamarket/web:${TAG}
    environment: { <<: *app-env, ASPNETCORE_URLS: "http://+:8080" }
    expose: ["8080"]
    healthcheck: { test: ["CMD", "curl", "-f", "http://localhost:8080/healthz"], interval: 15s, timeout: 5s, retries: 5, start_period: 40s }
    depends_on: { migrator: { condition: service_completed_successfully }, postgres: { condition: service_healthy }, redis: { condition: service_healthy }, rabbitmq: { condition: service_healthy } }
    deploy: { resources: { limits: { memory: 1g, cpus: "1.5" } } }

  migrator:
    <<: *app-common
    image: ghcr.io/chinamarket/web:${TAG}
    command: ["dotnet", "ChinaMarket.Web.dll", "--migrate-only"]       # Program.cs: aplica Database.Migrate() com ConnectionStrings:Migrator e sai
    environment: *app-env
    restart: "no"
    depends_on: { postgres: { condition: service_healthy } }

  worker-supplier:    { <<: *app-common, image: "ghcr.io/chinamarket/worker-supplier:${TAG}",    environment: *app-env, shm_size: 1g, deploy: { resources: { limits: { memory: 1500m, cpus: "1.5" } } }, healthcheck: { test: ["CMD", "curl", "-f", "http://localhost:8081/healthz"], interval: 30s }, depends_on: { migrator: { condition: service_completed_successfully } } }
  worker-marketplace: { <<: *app-common, image: "ghcr.io/chinamarket/worker-marketplace:${TAG}", environment: *app-env, shm_size: 1g, deploy: { resources: { limits: { memory: 1500m, cpus: "1.5" } } }, healthcheck: { test: ["CMD", "curl", "-f", "http://localhost:8081/healthz"], interval: 30s }, depends_on: { migrator: { condition: service_completed_successfully } } }
  worker-purchase:    { <<: *app-common, image: "ghcr.io/chinamarket/worker-purchase:${TAG}",    environment: *app-env, shm_size: 1g, deploy: { resources: { limits: { memory: 1500m, cpus: "1" } } },   healthcheck: { test: ["CMD", "curl", "-f", "http://localhost:8081/healthz"], interval: 30s }, depends_on: { migrator: { condition: service_completed_successfully } } }

  postgres:
    image: timescale/timescaledb-ha:pg17
    restart: unless-stopped
    command: ["postgres", "-c", "shared_buffers=1GB", "-c", "effective_cache_size=3GB", "-c", "work_mem=16MB", "-c", "maintenance_work_mem=256MB", "-c", "max_connections=100", "-c", "shared_preload_libraries=timescaledb,pg_stat_statements", "-c", "log_min_duration_statement=500"]
    volumes: ["pg-data:/home/postgres/pgdata/data", "./ops/postgres/init:/docker-entrypoint-initdb.d:ro"]
    environment: { POSTGRES_PASSWORD_FILE: /run/secrets/pg_password }
    secrets: [pg_password]
    healthcheck: { test: ["CMD-SHELL", "pg_isready -U postgres"], interval: 10s, retries: 10 }
    deploy: { resources: { limits: { memory: 2500m } } }

  redis:    { image: "redis:7-alpine", restart: unless-stopped, command: ["redis-server", "--appendonly", "yes", "--maxmemory", "256mb", "--maxmemory-policy", "allkeys-lru"], volumes: ["redis-data:/data"], healthcheck: { test: ["CMD", "redis-cli", "ping"], interval: 10s } }
  rabbitmq: { image: "rabbitmq:3.13-management-alpine", restart: unless-stopped, volumes: ["rmq-data:/var/lib/rabbitmq"], healthcheck: { test: ["CMD", "rabbitmq-diagnostics", "-q", "ping"], interval: 15s }, deploy: { resources: { limits: { memory: 512m } } } }
  seq:      { image: "datalust/seq:2024.3", restart: unless-stopped, environment: { ACCEPT_EULA: "Y", SEQ_FIRSTRUN_ADMINPASSWORDHASH: "${SEQ_ADMIN_HASH}" }, volumes: ["seq-data:/data"], expose: ["80"], deploy: { resources: { limits: { memory: 1g } } } }

  backup:
    image: ghcr.io/chinamarket/backup:${TAG}      # alpine + postgresql16-client + rclone + age (Dockerfile em ops/backup/)
    restart: unless-stopped
    environment: { PGHOST: postgres, PGUSER: postgres, PGPASSWORD_FILE: /run/secrets/pg_password, RCLONE_CONFIG: /run/secrets/rclone_conf, BACKUP_CRON: "15 3 * * *", RESTORE_TEST_CRON: "45 4 * * 0", RETENTION_DAYS: "30", AGE_RECIPIENTS: "${BACKUP_AGE_RECIPIENTS}" }
    volumes: ["./ops/backup:/opt/backup:ro", "redis-data:/redis:ro", "./secrets:/secrets:ro"]
    secrets: [pg_password, rclone_conf]
    entrypoint: ["/opt/backup/entrypoint.sh"]     # crond em foreground

secrets:
  age_key:     { file: /etc/chinamarket/age.key }
  pg_password: { file: /etc/chinamarket/pg_password }
  rclone_conf: { file: /etc/chinamarket/rclone.conf }
volumes: { pg-data: {}, redis-data: {}, rmq-data: {}, seq-data: {}, caddy-data: {}, caddy-config: {} }
```
`ops/postgres/init/01-roles.sql` cria `chinamarket_migrator` (owner) e `chinamarket_app` (sem `UPDATE/DELETE` em `audit_log`, 06-06); as connection strings correspondentes ficam no SOPS. `Program.cs` do Web ganha o modo `--migrate-only` (`if (args.Contains("--migrate-only")) { await using var db = …; await db.Database.MigrateAsync(); return; }`) — não é API, é um comando de processo.

### 3. Caddyfile

`ops/caddy/Caddyfile`
```caddyfile
{
    email ops@{$DOMAIN}
    servers { trusted_proxies static private_ranges }
}

{$DOMAIN} {
    encode zstd gzip
    header {
        Strict-Transport-Security "max-age=31536000; includeSubDomains"
        X-Content-Type-Options nosniff
        X-Frame-Options SAMEORIGIN
        Referrer-Policy strict-origin-when-cross-origin
        Content-Security-Policy "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: https:; connect-src 'self' wss://{$DOMAIN}; frame-ancestors 'self'; frame-src 'self'"
        -Server
    }

    @blocked not remote_ip {$ALLOWLIST}
    respond @blocked "Acesso restrito" 403

    # noVNC (06-04): só com cookie de sessão válido do app
    handle_path /vnc/* {
        forward_auth web:8080 { uri /auth/check; copy_headers X-User }
        reverse_proxy novnc:8080
    }

    # Seq somente para Admin via forward_auth (UI interna)
    handle_path /seq/* {
        forward_auth web:8080 { uri /auth/check?role=Admin }
        reverse_proxy seq:80
    }

    # Blazor Server + SignalR: WebSocket passa nativamente; afinidade por cookie para quando houver 2+ réplicas
    handle {
        reverse_proxy web:8080 {
            lb_policy cookie chinamarket_affinity { }    # inócuo com 1 upstream; com 2 réplicas garante o circuito na mesma instância
            health_uri /healthz
            health_interval 15s
            transport http { read_timeout 0 write_timeout 0 }   # WebSocket de longa duração
            header_up X-Forwarded-Proto {scheme}
        }
    }
}
```
`ForwardedHeadersOptions` no Web (`KnownNetworks` = rede do Compose) para que cookies `Secure` e `Identity` funcionem atrás do proxy. Para 2 réplicas no futuro: `web` com `deploy.replicas: 2` + SignalR backplane Redis (`AddStackExchangeRedis`, já no CPM) + Data Protection já compartilhado (06-06) — documentado no README; **não** habilitado agora.

### 4. Pipeline de deploy

`.github/workflows/deploy.yml`: gatilho em tag `v*`; jobs: `build-push` (reusa `ci.yml`, publica `ghcr.io/chinamarket/{web,worker-*,backup}:{tag}` e `:latest`), `deploy` (ambiente `production` com aprovação manual; `appleboy/ssh-action` executando `ops/deploy.sh $TAG`):
```bash
# ops/deploy.sh
set -euo pipefail; cd /opt/chinamarket
export TAG="$1"; PREV=$(grep ^TAG= .env.prod | cut -d= -f2)
sed -i "s/^TAG=.*/TAG=$TAG/" .env.prod
docker compose -f docker-compose.yml -f docker-compose.prod.yml pull
docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d --remove-orphans
for i in $(seq 1 20); do curl -fs https://$DOMAIN/healthz && ok=1 && break; sleep 6; done
[ "${ok:-0}" = 1 ] || { echo "healthz falhou, rollback para $PREV"; sed -i "s/^TAG=.*/TAG=$PREV/" .env.prod; docker compose -f docker-compose.yml -f docker-compose.prod.yml up -d; exit 1; }
docker image prune -f
```
Migrations são *forward-only*; rollback de imagem só é seguro se a migration da tag nova for aditiva — regra de PR: migrations destrutivas exigem duas releases (expand/contract).

### 5. Backups e restore testado

`ops/backup/backup.sh` (cron 03:15 BRT):
```bash
#!/bin/sh
set -eu; TS=$(date +%Y%m%d-%H%M); DIR=/tmp/bk/$TS; mkdir -p $DIR
export PGPASSWORD=$(cat $PGPASSWORD_FILE)
pg_dump -h $PGHOST -U $PGUSER -d chinamarket -Fc -Z 6 -f $DIR/chinamarket.dump         # inclui data_protection_keys, audit_log, hypertables (pg_dump é timescale-aware)
cp /redis/dump.rdb $DIR/redis.rdb 2>/dev/null || true
tar czf $DIR/secrets.tgz -C /secrets prod.enc.yaml                              # já cifrado pelo SOPS
tar cf - -C /tmp/bk $TS | age -r $AGE_RECIPIENTS -o /tmp/bk/$TS.tar.age        # cifra o pacote com a chave dos sócios
rclone copy /tmp/bk/$TS.tar.age remote:chinamarket-backups/daily/ && rclone delete --min-age ${RETENTION_DAYS}d remote:chinamarket-backups/daily/
rm -rf /tmp/bk/$TS /tmp/bk/$TS.tar.age
curl -fs "https://api.telegram.org/bot$TG_TOKEN/sendMessage" -d chat_id=$TG_CHAT -d text="✅ backup $TS ok ($(rclone size remote:chinamarket-backups/daily/ --json | jq .bytes) bytes)" || true
```
`ops/backup/restore-test.sh` (domingo 04:45): baixa o último `.tar.age`, decifra com chave de teste do servidor, sobe `timescale/timescaledb-ha:pg17` efêmero (`docker run --rm`), `pg_restore -j 4`, valida `SELECT count(*) FROM purchase_order`, `supplier_product`, `data_protection_keys` > 0 e `SELECT timescaledb_pre_restore()/post_restore()` executados; grava resultado em `restore_test_log` (tabela no banco principal) e notifica Telegram com ✅/❌. Restore manual documentado no runbook (RTO alvo: 1h; RPO: 24h — aceitável para app interna; se o negócio exigir, ativar `archive_mode` + WAL-G).

### 6. Runbook operacional — `docs/runbook.md`

| Sintoma | Diagnóstico | Ação |
|---|---|---|
| **Banimento de conta** (`platform_account.status=banned`, login falha repetidamente, alerta `BlockRateHigh`) | Operações → Proxies/Contas; Seq signal `Scraping/Blocks`; screenshot do último run | 1) `tools account disable --id` (para de usar); 2) criar conta nova (e-mail dedicado), cadastrar via `tools account add` (segredo no SOPS); 3) novo fingerprint (conta nova ⇒ perfil novo); 4) revisar `SitePolicy` (reduzir `MaxPagesPerDay` 30%); 5) registrar em `audit_log` (`account.ban`) |
| **Banimento de IP/proxy** (`health_score<15`, `banned_until`) | Grafana `block_rate_by_proxy` | `ProxyJanitorJob` já reprovisiona; se > 50% do pool banido: trocar sub-rede/provedor (`ProxyProviderOptions`), abrir circuito manualmente por 2h (`tools circuit open --domain`) |
| **DOM quebrado** (alerta 06-03 `broken`, `scrape_run.items_failed` alto) | Screenshot do smoke; `selector_check.report` | 1) abrir a página no navegador, achar novo seletor (preferir `data-*`/role); 2) editar `selectors.{site}.json`, bump `version`, CHANGELOG; 3) `dotnet test --filter Category=Smoke` local com `SCRAPER_SMOKE=1`; 4) deploy (tag patch); 5) "Aprovar snapshot" em Operações; 6) reprocessar runs falhos (`tools scrape rerun --since`) |
| **Fila travada** (mensagens `ready` crescendo no RabbitMQ, `PurchaseStuck`) | `/rabbitmq` management; `docker logs worker-*`; `chinamarket_circuit_state` | 1) se circuito aberto: aguardar ou reabrir com justificativa; 2) se worker morto: `docker compose restart worker-x`; 3) se mensagem venenosa: mover `*_error` → inspecionar → `tools mq replay` ou descartar; 4) se lock Redis preso (`lock:purchase:*` sem TTL): `redis-cli DEL` + reprocessar |
| **Pedido preso em `AwaitingHuman`** | `/fila-humana` | Resolver via VNC/código; se expirou: pedido `Failed` → "Tentar novamente" em Pedidos |
| **Certificado/TLS** | `docker logs caddy` | Caddy renova sozinho; se DNS mudou, corrigir `A` record e `docker compose restart caddy` |
| **Disco cheio** | `df -h`, `docker system df` | `docker system prune`, verificar retenção de screenshots (06-06) e compressão Timescale (06-08) |
| **Perda da chave age do servidor** | apps não sobem (`SecretStoreUnavailableException`) | Gerar nova chave no servidor, `sops updatekeys` com a chave de um sócio, substituir `/etc/chinamarket/age.key`, `up -d` |
| **Restore completo** | VPS perdida | bootstrap.sh → clonar repo → restaurar `/etc/chinamarket/*` do cofre pessoal → `rclone copy` último backup → `age -d` → `pg_restore` em `postgres` vazio (com `timescaledb_pre_restore`) → `up -d` → validar `/healthz`, login, grid, Hangfire |

Cada procedimento tem "tempo esperado" e "como validar". Escalonamento: os 2 sócios no grupo Telegram de alertas.

### 7. Checklist de go-live — `docs/go-live-checklist.md`

- [ ] DNS `A` do domínio → IP da VPS; `ALLOWLIST` com IPs/ranges dos sócios (ou VPN)
- [ ] `bootstrap.sh` executado; SSH só por chave; UFW ativo; swap ativo
- [ ] `/etc/chinamarket/{age.key,pg_password,rclone.conf}` com `chmod 400`; `secrets/prod.enc.yaml` decifra com `sops -d` no servidor
- [ ] `docker compose … config` válido; `TAG` aponta para release assinada no GHCR
- [ ] `migrator` concluído; `data_protection_keys` populada; usuários internos criados (`tools user add` com 2FA para Admin)
- [ ] `platform_account` cadastradas (contas dedicadas), login manual feito 1× em cada site e `storage_state` salvo
- [ ] Pool de proxies provisionado (≥ 20 BR) e `health_score` inicial 70; `SitePolicy` revisada
- [ ] Smoke de seletores verde nos 4 sites; snapshots aprovados
- [ ] Dashboards Grafana carregados; alertas testados (forçar `CircuitOpen` via `tools circuit open`) e recebidos no Telegram/Slack
- [ ] Backup executado manualmente e `restore-test.sh` passou
- [ ] Teste ponta a ponta: 1 oportunidade real → Comprar (qty=MOQ) → `AddedToCart` → aprovar → `AwaitingPayment` → **pagamento manual** → `Completed`; trace visível no Tempo; `audit_log` com a aprovação
- [ ] Hangfire: jobs recorrentes ativos (scrapes Grupo 1, câmbio, smoke, janitor, retenção, custos, backup-check); Grupo 2 desabilitado até validação
- [ ] `docs/runbook.md` lido pelos 2 sócios; contatos e chaves pessoais em gerenciador de senhas

## Critérios de aceite (Given/When/Then)

1. **Given** VPS limpa Ubuntu 24.04, **When** `bootstrap.sh` + `deploy.sh v1.0.0`, **Then** `https://{DOMAIN}/healthz` responde 200 com certificado válido em < 10 min e `docker compose ps` mostra todos `healthy`/`exited(0)` (migrator).
2. **Given** IP fora de `ALLOWLIST`, **When** acessa a raiz, **Then** 403 de Caddy sem tocar o app.
3. **Given** usuário logado no grid, **When** 30 min de uso com SignalR, **Then** nenhuma reconexão de circuito causada pelo proxy (sem timeouts de WebSocket).
4. **Given** nova tag com imagem quebrada (healthz falha), **When** `deploy.sh`, **Then** rollback automático para a tag anterior e exit 1 no workflow.
5. **Given** 03:15, **When** `backup.sh` roda, **Then** objeto `.tar.age` no remoto, notificação Telegram, e backups > 30 dias removidos.
6. **Given** domingo 04:45, **When** `restore-test.sh` roda, **Then** `restore_test_log` recebe linha `ok` com contagens > 0 e duração; falha gera alerta ❌.
7. **Given** `docker compose restart web`, **When** sessão de bot é lida depois, **Then** `storage_state` decifra (anel DP no Postgres) e usuários continuam logados (cookie Identity válido).
8. **Given** limite de memória do `worker-supplier` (1500m), **When** Chromium estoura, **Then** o container reinicia (`restart: unless-stopped`) e o `healthcheck` volta a `healthy`; alerta `WorkerDown` só se > 5 min.

## Testes

- `tests/ChinaMarket.UnitTests/Ops/ComposeConfigTests.cs`: `docker compose -f … config` (via `Process`) sem erro; todos os serviços `app` têm `healthcheck`, `restart`, `deploy.resources.limits`; nenhuma porta publicada além de 80/443 (`Category=Ops`, requer Docker).
- `tests/ChinaMarket.UnitTests/Ops/CaddyfileTests.cs`: `caddy validate --config` em container; headers obrigatórios presentes.
- `ops/backup/restore-test.sh` é o teste de backup (automatizado semanalmente + executado no go-live).
- Teste de carga leve (`k6` script `ops/k6/grid.js`): 10 usuários virtuais por 5 min no grid; p95 < 500 ms e 0 erros 5xx, com Blazor Server via WebSocket (usa `k6/ws` só para o handshake; métricas principais via HTTP da página inicial).
- `MigrateOnlyTests`: `Program` com `--migrate-only` aplica migrations em Testcontainers e termina com exit 0.

## Definition of Done (checklist)

- [ ] `ops/vps/bootstrap.sh`, `docker-compose.prod.yml`, `ops/caddy/Caddyfile`, `ops/postgres/init/01-roles.sql`, `ops/deploy.sh`, `.env.prod.example`
- [ ] Modo `--migrate-only` no Web e serviço `migrator`; roles `chinamarket_migrator`/`chinamarket_app`
- [ ] `deploy.yml` com aprovação manual, publish GHCR por tag, rollback automático
- [ ] Imagem `backup` + `backup.sh` + `restore-test.sh` agendados; `restore_test_log`; notificações Telegram
- [ ] Caddy com TLS automático, headers, allowlist, `/vnc/*` e `/seq/*` com `forward_auth`, afinidade por cookie documentada
- [ ] `docs/runbook.md` (9 cenários) e `docs/go-live-checklist.md` revisados pelos sócios
- [ ] README atualizado: sticky session/2 réplicas, RTO/RPO, comandos de operação
- [ ] Critérios 1–8 verificados em staging (mesma VPS com `DOMAIN=staging.…`) antes do go-live

## Riscos e observações

- **VPS única é ponto único de falha**: aceito para app interna; RPO 24h. Se a operação crescer, primeiro passo é Postgres gerenciado (Hetzner não oferece; usar Neon/Supabase/Aiven com Timescale? — Timescale Cloud ou self-host em 2ª VPS com replicação streaming).
- **Let's Encrypt exige porta 80 aberta e DNS público**; com `ALLOWLIST` restritiva o desafio HTTP-01 ainda funciona porque a allowlist está dentro do site block, não no ACME handler — validar; alternativa DNS-01 via plugin Cloudflare.
- **`pg_dump` de hypertables comprimidas** funciona, mas o restore precisa de `timescaledb_pre_restore()`/`post_restore()` e a **mesma versão** da extensão — fixar tag da imagem (`pg17-ts2.17`) e registrar no runbook.
- **Contabo** tem rede/IO mais lentos que Hetzner e IPs com má reputação em alguns sites (irrelevante com proxies, mas afeta Rakumart "IP fixo confiável" — preferir Hetzner ou um IP residencial fixo dedicado para Rakumart).
- **Segredos em `/etc/chinamarket`** dependem da disciplina de backup pessoal dos sócios; a perda simultânea da chave age dos 2 sócios e do servidor torna `prod.enc.yaml` irrecuperável (as senhas dos sites ainda podem ser redefinidas manualmente).
- **Playwright precisa de `shm_size`** ≥ 512 MB ou `--disable-dev-shm-usage`; definido 1 GB nos workers.

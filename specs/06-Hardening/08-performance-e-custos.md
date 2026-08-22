# 08 — Performance (Timescale, índices, cache) e estimativa de custos mensais

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | devops-infra |
| Depende de | 00-03 (schema/hypertable), 04-01 (grid de oportunidades), 04-02 (gráfico de histórico), 06-02 (proxy usage), 06-05 (métricas de custo LLM/captcha) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Garantir que o banco e o app aguentem 6 meses de operação com os 2 grupos sem degradação: compressão e retenção da hypertable `price_history` (§7 "retenção de 30 dias comprimido"), *continuous aggregate* diário para os gráficos, índices revisados com `EXPLAIN ANALYZE` das 4 queries mais pesadas do grid de oportunidades, cache Redis da primeira página de oportunidades, limites explícitos de concorrência dos workers, e uma **tabela de custos mensais** (proxies, LLM, VPS, solver, storage) alimentada pelas métricas de 06-05 e consolidada na tela Operações.

## Contexto (trechos da arquitetura relevantes)

- §2.2: `price_history` é hypertable (`create_hypertable('price_history','captured_at')`) com índice `(entity_type, entity_id, captured_at DESC)`; índices HNSW em `title_embedding`.
- §7: "Backups: pg_dump diário + retenção de 30 dias de `price_history` comprimido (TimescaleDB compression)"; "VPS (Hetzner/Contabo, 4 vCPU/8 GB)"; "Escala: cada worker consome 1 fila; Purchase Worker com `prefetch=1`".
- §1.3 `OpportunityService.SearchAsync`: `Include` duplo, `Where(MarginPct >= f.MinMargin)`, `OrderByDescending(OpportunityScore)`, `Skip/Take`, `CountAsync`.
- §5.3: "Proxies: mínimo 20 IPs residenciais BR; custo R$ 150–400/mês (5–10 GB)". §9: "Custo de LLM: funil (só ~5% dos pares chegam ao LLM), cache 30 dias".
- §6: Detalhe do produto com gráfico de histórico (fornecedor × marketplace); tela Operações.
- Agente `qa-reviewer`: risco "N+1 em grids".

## Escopo — dentro / fora

**Dentro**
- Políticas Timescale: `compress_after 7d`, `drop_after 180d` bruto; continuous aggregate `price_history_daily` (retenção 2 anos); `OpportunityService.GetPriceHistoryAsync` lê do agregado quando `days > 30`.
- Índices: análise das queries Q1–Q4 com volume sintético (500k listings, 100k supplier products, 2M price_history) via `tools seed-perf`; índices compostos/parciais; revisão de `hnsw` (`ef_search`).
- Cache Redis (`IDistributedCache`) da primeira página por filtro padrão + invalidação por evento `OpportunitiesRecomputed`.
- `WorkerConcurrencyOptions`: `PrefetchCount`, `ConcurrentMessageLimit`, contextos Playwright simultâneos por worker, semáforo global de browsers; `MaxPoolSize` do Npgsql.
- `CostReportJob` + tabela `cost_snapshot` + painel "Custos" em Operações; tabela de estimativa neste spec.

**Fora**
- Sharding/replicação do Postgres; read replicas; CDN; mudança de VPS (06-09 decide o provedor).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Timescale: compressão, retenção e agregado contínuo

Migration `Hardening_TimescalePolicies` (SQL puro via `migrationBuilder.Sql`):
```sql
ALTER TABLE price_history SET (
  timescaledb.compress,
  timescaledb.compress_segmentby = 'entity_type, entity_id',
  timescaledb.compress_orderby   = 'captured_at DESC'
);
SELECT add_compression_policy('price_history', INTERVAL '7 days');
SELECT add_retention_policy('price_history', INTERVAL '180 days');
-- chunks de 7 dias (default é 7d; explícito para clareza)
SELECT set_chunk_time_interval('price_history', INTERVAL '7 days');

CREATE MATERIALIZED VIEW price_history_daily
WITH (timescaledb.continuous) AS
SELECT time_bucket('1 day', captured_at) AS day,
       entity_type, entity_id,
       min(price_brl) AS min_brl, max(price_brl) AS max_brl, avg(price_brl) AS avg_brl,
       last(price_brl, captured_at) AS last_brl,
       max(sold_count) AS sold_count,
       count(*) AS samples
FROM price_history
GROUP BY day, entity_type, entity_id
WITH NO DATA;
SELECT add_continuous_aggregate_policy('price_history_daily',
  start_offset => INTERVAL '3 days', end_offset => INTERVAL '1 hour', schedule_interval => INTERVAL '1 hour');
SELECT add_retention_policy('price_history_daily', INTERVAL '730 days');
CREATE INDEX ix_phd_entity ON price_history_daily (entity_type, entity_id, day DESC);
```
`Down` remove políticas e a view. Entidade keyless `PriceHistoryDaily` mapeada com `ToView("price_history_daily")`. `OpportunityService.GetPriceHistoryAsync(productId, days)`: `days <= 30` → `price_history` bruto; `> 30` → `price_history_daily` (`last_brl`). Gráfico ApexCharts recebe a série já reduzida a ≤ 400 pontos.

Estimativa de volume: 100k produtos + 500k anúncios capturados 2–4×/dia ≈ 1,5–2,4M linhas/dia → ~60 bytes/linha bruto ≈ 120 MB/dia; comprimido (segmentby + orderby) ~8–12× → 6 meses ≈ 2–3 GB. Cabe no disco de 80 GB previsto em 06-09.

### 2. Índices revisados — queries do grid (Q1–Q4)

`tools/ChinaMarket.Tools seed-perf --supplier 100000 --listings 500000 --history 2000000` gera dados sintéticos (Bogus) com embeddings aleatórios normalizados. Script `ops/sql/explain-grid.sql` roda `EXPLAIN (ANALYZE, BUFFERS)` e salva em `ops/sql/explain-results/{data}.md`.

| # | Query | Índice proposto | Meta (p95, 500k anúncios) |
|---|---|---|---|
| Q1 | grid padrão: `opportunity` filtrado por `margin_pct >= :min` e `group`, ordenado por `opportunity_score DESC`, paginado | `CREATE INDEX ix_opportunity_score ON opportunity (opportunity_score DESC, id) WHERE margin_pct >= 20;` (parcial para o filtro padrão) + `ix_opportunity_match (product_match_id)` | < 40 ms |
| Q2 | `COUNT(*)` do mesmo filtro | mesmo índice; trocar `CountAsync` exato por contagem estimada quando `total > 10.000` (`SELECT reltuples`… ou `EXPLAIN` JSON) — `PagedResult.TotalIsEstimate` | < 15 ms |
| Q3 | filtro por plataforma/categoria do fornecedor (join `product_match → supplier_product → category`) | `ix_supplier_product_category_platform (category_id, platform_id) INCLUDE (title_raw, image_url, moq)`; `ix_product_match_supplier (supplier_product_id) INCLUDE (marketplace_listing_id, status, llm_confidence)` | < 60 ms |
| Q4 | busca vetorial do match (`ORDER BY title_embedding <=> :q LIMIT 20` com `WHERE platform_id = :p`) | manter `hnsw (m=16, ef_construction=64)`; `SET LOCAL hnsw.ef_search = 60` na query; índice **parcial por plataforma** (`WHERE platform_id = 3`) para ML, pois o filtro pós-HNSW descarta candidatos | < 25 ms |

Regras de implementação em `OpportunityService.SearchAsync`:
- substituir os dois `Include` por **projeção direta** (`Select` para `OpportunityRow`) — elimina hidratação de entidades e N+1 (já é regra do agente `blazor-mudblazor-ui`, reforçar);
- paginação *keyset* opcional (`WHERE (opportunity_score, id) < (:lastScore, :lastId)`) para "carregar mais"; `MudDataGrid` ServerData continua offset para a primeira 20 páginas (`Skip ≤ 2000`), além disso força keyset;
- `computed_at` indexado (`ix_opportunity_computed (computed_at DESC)`) para o filtro "atualizadas nas últimas 24h".

Recalcular `opportunity` é feito em lote pelo `OpportunityRecomputeJob` (a cada 15 min após câmbio) com `ExecuteUpdateAsync` em vez de carregar entidades; após o job, publicar `OpportunitiesRecomputed` no Redis.

### 3. Cache Redis de oportunidades

`src/ChinaMarket.Web/Services/OpportunityCache.cs`
```csharp
public sealed class OpportunityCache(IDistributedCache cache, IConnectionMultiplexer redis)
{
    private static string Key(OpportunityFilter f) => $"opp:v2:{f.Group}:{f.Platform}:{f.MinMargin}:{f.Sort}:{f.Page}:{f.Size}";
    public async Task<PagedResult<OpportunityRow>> GetOrAddAsync(OpportunityFilter f, Func<Task<PagedResult<OpportunityRow>>> factory, CancellationToken ct)
    {
        if (!f.IsCacheable) return await factory();                 // filtros de texto livre/avançados não cacheiam
        var bytes = await cache.GetAsync(Key(f), ct);
        if (bytes is not null) return JsonSerializer.Deserialize<PagedResult<OpportunityRow>>(bytes)!;
        var result = await factory();
        await cache.SetAsync(Key(f), JsonSerializer.SerializeToUtf8Bytes(result), new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) }, ct);
        return result;
    }
    public Task InvalidateAllAsync() => DeleteByPrefixAsync("opp:v2:");   // SCAN + DEL em lote; chamado pelo consumidor de OpportunitiesRecomputed
}
```
`IsCacheable` = sem texto livre, `Page < 5`, filtros dentro dos valores padrão do `MudSelect`. Métrica `chinamarket_cache_total{name=opportunities,hit}`. O gráfico de histórico cacheia 1h por `(productId, days)`.

### 4. Limites de concorrência

`src/ChinaMarket.Core/Messaging/MassTransitExtensions.cs` — por fila:
```csharp
cfg.ReceiveEndpoint("scrape.supplier",    e => { e.PrefetchCount = 2; e.ConcurrentMessageLimit = 2; e.UseMessageRetry(r => r.Exponential(3, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10))); });
cfg.ReceiveEndpoint("scrape.marketplace", e => { e.PrefetchCount = 2; e.ConcurrentMessageLimit = 2; /* idem */ });
cfg.ReceiveEndpoint("match",              e => { e.PrefetchCount = 8; e.ConcurrentMessageLimit = 4; });   // I/O de LLM
cfg.ReceiveEndpoint("purchase",           e => { e.PrefetchCount = 1; e.ConcurrentMessageLimit = 1; });   // §7
```
`BrowserPool` (Scraping.Core): 1 `IBrowser` por processo, `SemaphoreSlim(MaxContexts)` com `Scraping:MaxContextsPerWorker=2` (cada contexto ≈ 150–250 MB RSS); `BrowserRecycleAfterPages=200` para conter vazamento de memória do Chromium. Npgsql: `Maximum Pool Size=30` no Web, `10` por worker (total < `max_connections=100`). `MatchingOptions.LlmMaxParallel=4` + `RateLimiter` (`TokenBucketRateLimiter` 60 req/min) para respeitar o TPM do provedor. Hangfire: `WorkerCount=4`. Documentar em `ops/README.md` a tabela de memória esperada por container (Web 600 MB, worker 900 MB cada, Postgres 1,5 GB, Redis 200 MB, RabbitMQ 300 MB, observabilidade 1,2 GB → ≈ 6,3 GB de 8 GB).

### 5. Custos — coleta e tabela

`cost_snapshot (id, month char(7), item varchar(30), qty numeric, unit varchar(10), unit_cost_brl numeric, total_brl numeric, source varchar(20), captured_at)` — preenchida por `CostReportJob` (diário 23:50): proxies (GB via `IProxyProvider.GetUsageAsync` × preço/GB), LLM (`chinamarket_llm_cost_usd_total` via consulta Prometheus HTTP API ou contador interno persistido), solver (`captcha:spend:{mês}` do Redis), VPS/storage (valores fixos em `CostOptions`). Câmbio USD/BRL do `IFxRateProvider`. Tela Operações → aba "Custos": `MudTable` mês corrente vs. estimativa + `ApexChart` de tendência.

**Estimativa mensal (operação com Grupos 1 e 2, ~100k produtos, ~3k matches/dia para LLM, USD 5,60):**

| Item | Premissa | Qtd/mês | Custo unitário | Total (R$) |
|---|---|---|---|---|
| VPS (Hetzner CX42 / Contabo VPS M) | 8 vCPU/16 GB recomendado p/ observabilidade; 4/8 mínimo | 1 | € 16–20 ≈ R$ 100–125 | **120** |
| Disco extra / snapshots | 80 GB volume + backups | 1 | ≈ R$ 30 | **30** |
| Object storage (Backblaze B2 / Hetzner Object Storage) | screenshots 30d ≈ 15 GB + backups 30 GB | 45 GB | R$ 0,03/GB | **5** |
| Proxies residenciais BR/US | 20 IPs sticky, ~2.500 páginas/dia × 1,2 MB ≈ 90 GB/mês *(com bloqueio de imagens/fontes via `route.AbortAsync` cai para ~25 GB)* | 25 GB | US$ 4–8/GB → R$ 22–45 | **550–1.100** → meta **600** com bloqueio de assets |
| LLM juiz (`gpt-4o-mini`) | 3.000 pares/dia × 30 × 650 tokens (500 in/150 out) com 40% cache hit | 54k chamadas | US$ 0,000165 | **50** |
| Embeddings (`text-embedding-3-small`) | 20k títulos novos/dia × 30 × 40 tokens | 24M tokens | US$ 0,02/1M | **3** |
| Queries LLM de busca (opcional) | 5k/mês | 5k | US$ 0,0001 | **3** |
| Solver de CAPTCHA | teto US$ 15 (06-04), uso esperado ~800 desafios | 800 | US$ 1,2/1000 | **6 (teto 84)** |
| API Mercado Livre | gratuita dentro de quotas | — | 0 | **0** |
| Telegram/Slack/Grafana OSS | — | — | 0 | **0** |
| Domínio + TLS (Let's Encrypt) | `.com.br` | 1/12 | R$ 40/ano | **4** |
| **Total estimado** | | | | **≈ R$ 820–1.400/mês** (proxies dominam) |

Sensibilidades: dobrar keywords do Grupo 2 ⇒ +R$ 250 em proxies; migrar juiz para ML.NET após 2k rótulos (§3.2 estágio 6) ⇒ −R$ 40; desligar Shopee via scraping e manter só ML API ⇒ −R$ 300. `CostOptions` em `appsettings` guarda os unitários; `CostReportJob` compara real × estimado e alerta (`INotifier`) quando real > 1,3× estimado.

### 6. Bloqueio de assets (redução de banda de proxy)

`ScraperBase`: `await ctx.RouteAsync("**/*", r => r.Request.ResourceType is "image" or "font" or "media" && !policy.KeepImages ? r.AbortAsync() : r.ContinueAsync())`. Exceção: página de produto precisa de 1 imagem principal (`image_url` é só a URL; não baixar). Shopee/ML detectam ausência total de imagens? Não em nível de rede — mas manter `stylesheet` e `script`. Métrica `chinamarket_proxy_bytes_total{platform}` via `response.HeadersArray` `content-length` para validar a economia.

## Critérios de aceite (Given/When/Then)

1. **Given** `price_history` com chunks > 7 dias, **When** o job de compressão roda (`SELECT compress_chunk` forçado no teste), **Then** `hypertable_compression_stats` mostra razão ≥ 6× e `SELECT` por `(entity_type, entity_id)` continua < 50 ms.
2. **Given** `GetPriceHistoryAsync(id, 180)`, **When** executado, **Then** consulta `price_history_daily` (verificado por `EXPLAIN` capturado em teste com `ToQueryString`) e devolve ≤ 400 pontos.
3. **Given** base sintética de 500k anúncios/100k produtos, **When** Q1–Q4 rodam 50× cada, **Then** p95 dentro das metas da tabela e nenhum `Seq Scan` em `opportunity`/`product_match` no plano.
4. **Given** a mesma página de grid pedida 2× em 10 min, **When** observado o Postgres (`pg_stat_statements`), **Then** a segunda não executa Q1/Q2 e `chinamarket_cache_total{hit=true}` incrementa.
5. **Given** `OpportunitiesRecomputed` publicado, **When** próximo request do grid, **Then** cache miss e dados novos.
6. **Given** worker supplier com `MaxContextsPerWorker=2` e 5 mensagens na fila, **When** processando, **Then** no máximo 2 `IBrowserContext` abertos (assert em `BrowserPool.ActiveCount`) e RSS do container < 1,2 GB.
7. **Given** `CostReportJob` no fim do mês com 25 GB de proxy e 54k chamadas de LLM, **When** executado, **Then** `cost_snapshot` soma ≈ R$ 650 ± 5% nos itens variáveis e a aba Custos exibe os valores.
8. **Given** `KeepImages=false`, **When** scrape de 100 páginas Shopee, **Then** `chinamarket_proxy_bytes_total` ≤ 40% do valor com `KeepImages=true`.

## Testes

- `tests/ChinaMarket.UnitTests/Data/TimescalePoliciesTests.cs` (Testcontainers `timescale/timescaledb-ha:pg17`, `Category=Integration`): migration aplica, políticas existem (`timescaledb_information.jobs`), agregado materializa, compressão forçada.
- `tests/ChinaMarket.UnitTests/Web/OpportunityServiceQueryShapeTests.cs`: `ToQueryString()` não contém `LEFT JOIN … supplier_product` duplicado nem `Include`; usa o índice parcial quando `MinMargin >= 20` (verificação via `EXPLAIN` em Testcontainers).
- `tests/ChinaMarket.UnitTests/Web/OpportunityCacheTests.cs` (Testcontainers Redis): hit/miss, `IsCacheable`, invalidação por prefixo.
- `tests/ChinaMarket.UnitTests/Scraping/BrowserPoolTests.cs`: semáforo, reciclagem após N páginas.
- `tests/ChinaMarket.UnitTests/Jobs/CostReportJobTests.cs`: fontes fake → totais; alerta > 1,3×.
- Benchmark reproduzível: `ops/sql/explain-grid.sql` + `make perf-seed perf-explain`, resultados commitados em `ops/sql/explain-results/`.

## Definition of Done (checklist)

- [ ] Migration `Hardening_TimescalePolicies` (compressão 7d, retenção 180d, `price_history_daily` 730d) aplicada; `GetPriceHistoryAsync` usa o agregado para > 30 dias
- [ ] Índices Q1–Q4 criados por migration `Hardening_GridIndexes`; `explain-results/` com planos antes/depois e p95 medidos
- [ ] `OpportunityService.SearchAsync` sem `Include`, com projeção, contagem estimada e keyset além da página 20
- [ ] `OpportunityCache` + invalidação por `OpportunitiesRecomputed`; histórico cacheado 1h
- [ ] Limites: MassTransit por fila, `BrowserPool`, Npgsql pool, `LlmMaxParallel` + rate limiter, Hangfire `WorkerCount`; tabela de memória em `ops/README.md`
- [ ] Bloqueio de assets por `SitePolicy.KeepImages` e métrica de bytes
- [ ] `cost_snapshot` + `CostReportJob` + aba Custos em Operações; `CostOptions` com unitários da tabela
- [ ] Testes listados verdes

## Riscos e observações

- **Compressão bloqueia `UPDATE/DELETE`** em chunks comprimidos (Timescale 2.x permite, mas é lento): `price_history` é append-only; garantir que nenhum código atualiza linhas antigas (teste de guarda procurando `PriceHistory` em `Update`/`Remove`).
- **Continuous aggregate com `last()`** exige Timescale ≥ 2.7; a imagem `timescaledb-ha:pg17` atende. Em `pgvector/pgvector:pg17` + Timescale instalado manualmente, validar versão.
- **Índice parcial `WHERE margin_pct >= 20`** só serve ao filtro padrão; se o usuário baixar para 10%, cai no índice geral `(opportunity_score DESC)` — aceitável.
- **Contagem estimada** pode confundir usuários: exibir "≈ 12.300" quando `TotalIsEstimate`.
- **Custos de proxy variam 2×** entre provedores e por taxa de retry; a métrica `chinamarket_proxy_bytes_total` é a fonte da verdade — revisar a tabela após o primeiro mês real.
- **Memória** é o gargalo do VPS de 8 GB com observabilidade ligada; se necessário, mover Grafana/Tempo/Prometheus para um segundo VPS barato (R$ 40) antes de subir para 16 GB.

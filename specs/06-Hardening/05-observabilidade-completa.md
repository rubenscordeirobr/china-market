# 05 — Observabilidade completa: Grafana provisionado, alertas, traces ponta a ponta e Seq

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | devops-infra |
| Depende de | 00-02 (Compose/Seq), 00-04 (OTel básico no Web), 06-02 (métricas de proxy/circuito), 06-04 (métricas de captcha), 05-02 (purchase_step_duration) |
| Estimativa | 2,5d |
| Status | todo |

## Objetivo

Fechar o ciclo de observabilidade prometido em §5.3 e §7: (a) **Prometheus + Grafana** no Compose com dashboards **provisionados por arquivo JSON** (nada criado à mão na UI) cobrindo `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `avg_page_time`, `purchase_step_duration` e custo de LLM; (b) **regras de alerta** (Grafana Alerting → Telegram/Slack, reaproveitando os webhooks de 06-03); (c) **traces OpenTelemetry ponta a ponta** Web → RabbitMQ → Worker → Playwright com propagação de contexto via MassTransit e spans por passo de navegação; (d) **Seq** com queries e sinais salvos, correlacionados por `trace_id`.

## Contexto (trechos da arquitetura relevantes)

- §5.3: "Observabilidade: OpenTelemetry → Grafana/Seq; métricas `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `avg_page_time`".
- §7: "Logs/Trace: Serilog → Seq; Playwright Tracing ligado em falhas".
- §1 fluxo: Web publica `PurchaseRequested`/`ScrapeRequested` no RabbitMQ (MassTransit) → Workers → Playwright; eventos de progresso voltam por Redis Pub/Sub.
- §3.2/§9: custo de LLM é risco ("funil … cache 30 dias"); precisa ser medido por chamada (tokens in/out, modelo).
- Agente `devops-infra`: "OpenTelemetry (traces + métricas) com exporter OTLP; métricas customizadas: `scrape_success_rate`, `block_rate_by_proxy`, `captcha_rate`, `purchase_step_duration`"; CPM já tem `OpenTelemetry.*`, `Npgsql.OpenTelemetry`.

## Escopo — dentro / fora

**Dentro**
- Serviços Compose `otel-collector`, `prometheus`, `grafana`, `tempo` (traces) no perfil `observability`; Seq permanece.
- `ChinaMarket.Core/Telemetry/ArbiTelemetry.cs`: `ActivitySource`/`Meter` únicos + extensão `AddChinaMarketTelemetry(builder, serviceName)` usada pelos 4 processos.
- Instrumentação MassTransit (propagação W3C), EF/Npgsql, HTTP, Runtime; spans customizados de Playwright (`page.goto`, `scrape.item`, `purchase.step`), LLM (`llm.judge`, `llm.embed`).
- 3 dashboards JSON: `chinamarket-scraping.json`, `chinamarket-purchase.json`, `chinamarket-costs.json`; 1 arquivo de alert rules; datasources provisionados.
- Seq: `seq/signals.json` e `seq/queries.json` importados via API no `make seq-import`.

**Fora**
- Dashboards de negócio (margem/oportunidades) — ficam na própria aplicação; SLOs formais; APM pago.

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Compose — perfil `observability`

`docker-compose.yml` (trecho)
```yaml
  otel-collector:
    image: otel/opentelemetry-collector-contrib:0.115.0
    command: ["--config=/etc/otelcol/config.yaml"]
    volumes: ["./ops/otel/collector.yaml:/etc/otelcol/config.yaml:ro"]
    ports: ["4317:4317"]           # OTLP gRPC (apps → collector)
    profiles: ["observability"]
  tempo:
    image: grafana/tempo:2.6.1
    command: ["-config.file=/etc/tempo.yaml"]
    volumes: ["./ops/tempo/tempo.yaml:/etc/tempo.yaml:ro", "tempo-data:/var/tempo"]
    profiles: ["observability"]
  prometheus:
    image: prom/prometheus:v2.55.1
    command: ["--config.file=/etc/prometheus/prometheus.yml", "--storage.tsdb.retention.time=30d"]
    volumes: ["./ops/prometheus/prometheus.yml:/etc/prometheus/prometheus.yml:ro", "prom-data:/prometheus"]
    profiles: ["observability"]
  grafana:
    image: grafana/grafana:11.3.0
    environment:
      - GF_SECURITY_ADMIN_PASSWORD=${GRAFANA_ADMIN_PASSWORD}
      - GF_USERS_ALLOW_SIGN_UP=false
    volumes:
      - ./ops/grafana/provisioning:/etc/grafana/provisioning:ro
      - ./ops/grafana/dashboards:/var/lib/grafana/dashboards:ro
      - grafana-data:/var/lib/grafana
    ports: ["3000:3000"]
    depends_on: [prometheus, tempo]
    profiles: ["observability"]
```
`ops/otel/collector.yaml`: receivers `otlp` (grpc 4317); processors `batch`, `resource` (adiciona `deployment.environment`); exporters `otlp/tempo` (tempo:4317), `prometheus` (`:8889`, `enable_open_metrics`, `resource_to_telemetry_conversion: enabled`), `debug` (só dev). `prometheus.yml` faz scrape de `otel-collector:8889` a cada 15 s.

### 2. Telemetria compartilhada no Core

`src/ChinaMarket.Core/Telemetry/ArbiTelemetry.cs`
```csharp
public static class ArbiTelemetry
{
    public const string ServiceNamespace = "chinamarket";
    public static readonly ActivitySource Source = new("ChinaMarket", "1.0");
    public static readonly Meter Meter = new("ChinaMarket", "1.0");

    // métricas de scraping
    public static readonly Counter<long> ScrapeItems   = Meter.CreateCounter<long>("chinamarket_scrape_items_total", description: "itens por resultado", unit: "{item}");   // tags platform, outcome=ok|failed|blocked
    public static readonly Histogram<double> PageTime  = Meter.CreateHistogram<double>("chinamarket_page_seconds", unit: "s");                                               // tags platform, step=goto|parse
    public static readonly Counter<long> Requests      = Meter.CreateCounter<long>("chinamarket_request_total");                                                              // tags platform, proxy_id
    public static readonly Counter<long> Blocks        = Meter.CreateCounter<long>("chinamarket_block_total");                                                                // tags platform, proxy_id, signal
    public static readonly Counter<long> Captchas      = Meter.CreateCounter<long>("chinamarket_captcha_total");                                                              // tags platform, kind, outcome
    // compra
    public static readonly Histogram<double> PurchaseStep = Meter.CreateHistogram<double>("chinamarket_purchase_step_seconds", unit: "s");                                   // tags platform, step, status
    public static readonly Counter<long> OrdersByStatus   = Meter.CreateCounter<long>("chinamarket_order_transitions_total");                                                // tags from, to
    // LLM
    public static readonly Counter<long> LlmTokens     = Meter.CreateCounter<long>("chinamarket_llm_tokens_total");       // tags model, direction=input|output, purpose=judge|embed|query
    public static readonly Counter<double> LlmCostUsd  = Meter.CreateCounter<double>("chinamarket_llm_cost_usd_total");  // tags model, purpose
    public static readonly Counter<long> LlmCacheHits  = Meter.CreateCounter<long>("chinamarket_llm_cache_total");       // tags hit=true|false
}
```
`src/ChinaMarket.Core/Telemetry/TelemetryExtensions.cs`
```csharp
public static IHostApplicationBuilder AddChinaMarketTelemetry(this IHostApplicationBuilder b, string serviceName)
{
    var otlp = b.Configuration["Otel:Endpoint"] ?? "http://otel-collector:4317";
    b.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService(serviceName, ArbiTelemetry.ServiceNamespace, serviceInstanceId: Environment.MachineName)
                                 .AddAttributes([new("deployment.environment", b.Environment.EnvironmentName)]))
        .WithTracing(t => t.AddSource("ChinaMarket").AddSource("MassTransit")      // MassTransit emite DiagnosticSource próprio
                           .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/_blazor"))
                           .AddHttpClientInstrumentation().AddNpgsql()
                           .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(b.Environment.IsProduction() ? 0.25 : 1.0)))
                           .AddOtlpExporter(o => o.Endpoint = new Uri(otlp)))
        .WithMetrics(m => m.AddMeter("ChinaMarket").AddMeter("MassTransit").AddRuntimeInstrumentation().AddAspNetCoreInstrumentation().AddHttpClientInstrumentation()
                           .AddView("chinamarket_page_seconds", new ExplicitBucketHistogramConfiguration { Boundaries = [0.5, 1, 2, 3, 5, 8, 13, 21, 34] })
                           .AddView("chinamarket_purchase_step_seconds", new ExplicitBucketHistogramConfiguration { Boundaries = [1, 2, 5, 10, 20, 40, 60, 120, 300] })
                           .AddOtlpExporter(o => o.Endpoint = new Uri(otlp)));
    return b;
}
```
Chamado em `Program.cs` dos 4 processos (`"chinamarket-web"`, `"chinamarket-worker-supplier"`, `"chinamarket-worker-marketplace"`, `"chinamarket-worker-purchase"`). Serilog: `Enrich.WithSpan()` (pacote `Serilog.Enrichers.Span`, adicionar ao CPM) para que todo log no Seq tenha `TraceId`/`SpanId`.

### 3. Propagação de contexto via MassTransit

MassTransit 8 já propaga `traceparent` nos headers e cria spans `send`/`receive`/`consume` quando `AddSource("MassTransit")` está ativo — **não** escrever propagador manual. Verificar em `MassTransitExtensions.cs` que nenhum filtro zera `Activity.Current`. Para que compra e scrape sejam **um único trace** do clique ao Playwright:

```csharp
// OrderService.CreateAsync — o span raiz nasce na requisição Blazor (SignalR circuit); nomeamos para facilitar busca
using var act = ArbiTelemetry.Source.StartActivity("order.create", ActivityKind.Internal);
act?.SetTag("order.id", order.Id).SetTag("opportunity.id", opportunityId).SetTag("user.id", userId);
await bus.Publish(new PurchaseRequested(order.Id), ct);   // MassTransit injeta traceparent
```
No consumer, `Activity.Current` já é o span `consume`; os passos criam filhos:
```csharp
// PurchaseRequestedConsumer / PurchasePipeline
using var step = ArbiTelemetry.Source.StartActivity($"purchase.{stepName}", ActivityKind.Internal);
step?.SetTag("order.id", orderId).SetTag("platform", platform).SetTag("bot_session.id", session.Id).SetTag("proxy.id", session.ProxyId);
var sw = Stopwatch.StartNew();
try { await action(); step?.SetStatus(ActivityStatusCode.Ok); ArbiTelemetry.PurchaseStep.Record(sw.Elapsed.TotalSeconds, new("platform", platform), new("step", stepName), new("status", "ok")); }
catch (Exception ex) { step?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex); ArbiTelemetry.PurchaseStep.Record(sw.Elapsed.TotalSeconds, new("platform", platform), new("step", stepName), new("status", "error")); throw; }
```
Eventos de progresso pelo Redis Pub/Sub (`OrderStepChanged`) carregam `TraceId` como campo do record para que a timeline na UI mostre o link "Abrir trace" (`{Grafana}/explore?…tempo…{traceId}`).

`ScraperBase.NavigateAsync` cria `page.goto` com tags `http.url` (sem query string), `platform`, `proxy.id`, `block.signal`, e registra `PageTime`. Cada item parseado vira evento (`act.AddEvent`) e não span (evita milhares de spans). Playwright Tracing (`Tracing.StartAsync`) em falha é salvo no blob e o caminho vai na tag `playwright.trace_url`.

LLM (`ChinaMarket.Matching`): `DelegatingChatClient` customizado `TelemetryChatClient` que envolve `IChatClient` (além de `UseOpenTelemetry()` do M.E.AI) e registra `LlmTokens` (de `UsageDetails`), `LlmCostUsd` (tabela `LlmPricing` em `appsettings`: `gpt-4o-mini` in 0,15/out 0,60 USD por 1M; `text-embedding-3-small` 0,02/1M) e `LlmCacheHits`.

### 4. Dashboards provisionados

`ops/grafana/provisioning/datasources/ds.yaml` (Prometheus `uid: prom`, Tempo `uid: tempo` com `tracesToLogsV2` apontando para Seq via URL template). `ops/grafana/provisioning/dashboards/dash.yaml` aponta para `/var/lib/grafana/dashboards` (`foldersFromFilesStructure: true`).

`ops/grafana/dashboards/chinamarket-scraping.json` (resumo dos painéis; JSON completo no repositório):
```json
{ "uid": "chinamarket-scraping", "title": "ChinaMarket · Scraping", "refresh": "1m", "time": { "from": "now-24h" },
  "templating": { "list": [ { "name": "platform", "type": "query", "query": "label_values(chinamarket_request_total, platform)", "multi": true, "includeAll": true } ] },
  "panels": [
    { "type": "stat", "title": "scrape_success_rate (24h)", "gridPos": {"x":0,"y":0,"w":6,"h":4},
      "targets": [{ "expr": "sum(increase(chinamarket_scrape_items_total{outcome=\"ok\",platform=~\"$platform\"}[24h])) / sum(increase(chinamarket_scrape_items_total{platform=~\"$platform\"}[24h]))" }],
      "fieldConfig": { "defaults": { "unit": "percentunit", "thresholds": { "steps": [ {"color":"red","value":null}, {"color":"orange","value":0.85}, {"color":"green","value":0.95} ] } } } },
    { "type": "timeseries", "title": "block_rate_by_proxy (1h)", "gridPos": {"x":6,"y":0,"w":18,"h":8},
      "targets": [{ "expr": "sum by (proxy_id) (rate(chinamarket_block_total{platform=~\"$platform\"}[1h])) / sum by (proxy_id) (rate(chinamarket_request_total{platform=~\"$platform\"}[1h]))", "legendFormat": "proxy {{proxy_id}}" }],
      "fieldConfig": { "defaults": { "unit": "percentunit", "max": 1 } } },
    { "type": "stat", "title": "captcha_rate (24h)", "targets": [{ "expr": "sum(increase(chinamarket_captcha_total{platform=~\"$platform\"}[24h])) / sum(increase(chinamarket_request_total{platform=~\"$platform\"}[24h]))" }], "fieldConfig": { "defaults": { "unit": "percentunit" } } },
    { "type": "timeseries", "title": "avg_page_time (p50/p95)", "targets": [
        { "expr": "histogram_quantile(0.50, sum by (le, platform) (rate(chinamarket_page_seconds_bucket{platform=~\"$platform\"}[5m])))", "legendFormat": "p50 {{platform}}" },
        { "expr": "histogram_quantile(0.95, sum by (le, platform) (rate(chinamarket_page_seconds_bucket{platform=~\"$platform\"}[5m])))", "legendFormat": "p95 {{platform}}" } ], "fieldConfig": { "defaults": { "unit": "s" } } },
    { "type": "state-timeline", "title": "Circuit breakers", "targets": [{ "expr": "chinamarket_circuit_state", "legendFormat": "{{domain}}" }],
      "fieldConfig": { "defaults": { "mappings": [ {"type":"value","options":{"0":{"text":"fechado","color":"green"},"1":{"text":"ABERTO","color":"red"},"2":{"text":"meio-aberto","color":"orange"}}} ] } } },
    { "type": "bargauge", "title": "Health score por proxy", "targets": [{ "expr": "chinamarket_proxy_health_score" }], "fieldConfig": { "defaults": { "min": 0, "max": 100, "thresholds": { "steps": [ {"color":"red","value":null}, {"color":"orange","value":40}, {"color":"green","value":70} ] } } } }
  ] }
```
`chinamarket-purchase.json`: heatmap `purchase_step_duration` por `step`; stat de pedidos por transição (`chinamarket_order_transitions_total`); tabela "pedidos em AwaitingHuman > 5 min" (fonte Postgres datasource opcional); p95 de `Queued→AddedToCart`.
`chinamarket-costs.json`: `sum(increase(chinamarket_llm_cost_usd_total[30d])) by (model, purpose)`, tokens/dia, taxa de cache (`hit/total`), custo de CAPTCHA (`chinamarket_captcha_cost_usd_total`), projeção mensal (`increase(...[7d]) * 30/7`), e painel de GB de proxy (gauge alimentado por `ProxyUsageJob` → `chinamarket_proxy_usage_gb`, 06-02 `GetUsageAsync`).

### 5. Alertas (Grafana Alerting provisionado)

`ops/grafana/provisioning/alerting/rules.yaml` — grupo `chinamarket` (avaliação 1 min), contact points `telegram-ops` e `slack-ops` (mesmos segredos de 06-03, via `GF_` env + `${...}` no YAML):

| Alerta | Expressão | For | Severidade |
|---|---|---|---|
| ScrapeSuccessLow | `scrape_success_rate[1h] < 0.80` | 15m | warning |
| BlockRateHigh | `sum(rate(chinamarket_block_total[15m])) by (platform) / sum(rate(chinamarket_request_total[15m])) by (platform) > 0.20` | 10m | critical |
| CircuitOpen | `max(chinamarket_circuit_state) by (domain) == 1` | 0m | warning |
| CaptchaRateHigh | `captcha_rate[1h] > 0.05` | 15m | warning |
| PageTimeSlow | `p95 chinamarket_page_seconds > 13` | 15m | warning |
| PurchaseStuck | `increase(chinamarket_order_transitions_total{to="AddedToCart"}[30m]) == 0 and increase(chinamarket_order_transitions_total{to="Queued"}[30m]) > 0` | 0m | critical |
| LlmCostBudget | `sum(increase(chinamarket_llm_cost_usd_total[30d])) > 40` | 0m | warning |
| WorkerDown | `absent_over_time(up{job="otel-collector"}[5m])` ou `absent(process_runtime_dotnet_gc_collections_count_total{service_name="chinamarket-worker-purchase"})` | 5m | critical |

### 6. Seq — sinais e queries salvas

`ops/seq/signals.json` (importados via `seqcli signal import`): `Scraping/Blocks` (`BlockSignal is not null`), `Purchase/Errors` (`SourceContext like 'ChinaMarket.Worker.Purchase%' and @Level = 'Error'`), `Circuit/Opened`, `Captcha/Human`. `ops/seq/queries.json`:
```sql
-- Itens por hora e plataforma
select time(1h) as t, Platform, count(*) from stream where @MessageTemplate like 'Item % upsert%' group by t, Platform
-- Pedidos que passaram por AwaitingHuman nas últimas 24h
select distinct(OrderId) from stream where Step = 'AwaitingHuman' and @Timestamp > Now() - 24h
-- Trace completo de um pedido (cole o TraceId vindo da timeline)
select @Timestamp, Application, @Message from stream where TraceId = '<id>' order by @Timestamp
```
`Makefile`: `seq-import: seqcli signal import -i ops/seq/signals.json --server http://localhost:5341`.

### 7. Health checks

`/healthz` (liveness) e `/readyz` (Postgres, Redis, RabbitMQ, Hangfire) já existem no Web (00-04); workers ganham `HealthCheckService` mínimo exposto em `:8081/healthz` (`MapHealthChecks` em `WebApplication` mínima dentro do worker **apenas** para health — não é API de negócio) e o Compose usa `healthcheck: curl -f http://localhost:8081/healthz`.

## Critérios de aceite (Given/When/Then)

1. **Given** `docker compose --profile infra --profile observability up`, **When** abrir `http://localhost:3000`, **Then** os 3 dashboards aparecem na pasta "ChinaMarket" sem edição manual e os datasources estão "working".
2. **Given** um clique em Comprar, **When** o pedido chega a `AddedToCart`, **Then** no Tempo existe 1 trace contendo spans `order.create` (chinamarket-web) → `PurchaseRequested send` → `consume` (chinamarket-worker-purchase) → `purchase.LoggedIn` … `purchase.AddedToCart` → `page.goto` filhos, todos com o mesmo `trace_id`.
3. **Given** o mesmo pedido, **When** buscar no Seq por `TraceId`, **Then** aparecem logs do Web e do Worker correlacionados.
4. **Given** 100 requisições com 25 bloqueios no proxy 7, **When** consultado `block_rate_by_proxy`, **Then** série `proxy 7` ≈ 0,25 e o alerta `BlockRateHigh` dispara após 10 min.
5. **Given** worker-purchase parado, **When** 5 min se passam, **Then** `WorkerDown` notifica Telegram.
6. **Given** 1.000 chamadas `llm.judge` com `gpt-4o-mini` (500 tokens in / 150 out), **When** visto `chinamarket-costs`, **Then** custo ≈ 1000×(500×0,15+150×0,60)/1e6 = US$ 0,165.
7. **Given** produção com sampler 25%, **When** um trace de compra é iniciado, **Then** todos os spans filhos herdam a decisão (`ParentBased`) — nunca um trace "quebrado" no worker.

## Testes

- `tests/ChinaMarket.UnitTests/Telemetry/TelemetryExtensionsTests.cs`: `AddChinaMarketTelemetry` registra `TracerProvider`/`MeterProvider`; `ActivitySource` "ChinaMarket" está listado.
- `tests/ChinaMarket.UnitTests/Telemetry/TracePropagationTests.cs`: MassTransit `InMemoryTestHarness` + `ActivityListener`: `Activity.Current.TraceId` no consumer == do publisher.
- `tests/ChinaMarket.UnitTests/Telemetry/TelemetryChatClientTests.cs`: `IChatClient` fake com `UsageDetails` → contadores com valores esperados (usar `MetricCollector<T>` de `Microsoft.Extensions.Diagnostics.Testing`).
- `tests/ChinaMarket.UnitTests/Ops/GrafanaDashboardsTests.cs`: cada JSON em `ops/grafana/dashboards` é válido, tem `uid` único e todo `expr` referencia métricas existentes na lista `ArbiTelemetry` (regex `chinamarket_[a-z_]+`).
- Verificação manual (documentada em `ops/README.md`): `curl localhost:8889/metrics | grep chinamarket_`.

## Definition of Done (checklist)

- [ ] Perfil `observability` no Compose (collector, tempo, prometheus, grafana) com volumes e healthchecks
- [ ] `ArbiTelemetry` + `AddChinaMarketTelemetry` usados nos 4 processos; Serilog com `TraceId`/`SpanId`
- [ ] Spans `order.create`, `purchase.{step}`, `page.goto`, `llm.judge`/`llm.embed`; `OrderStepChanged` carrega `TraceId` e timeline tem link "Abrir trace"
- [ ] Métricas: `chinamarket_scrape_items_total`, `chinamarket_page_seconds`, `chinamarket_request_total`, `chinamarket_block_total`, `chinamarket_captcha_total`, `chinamarket_purchase_step_seconds`, `chinamarket_order_transitions_total`, `chinamarket_llm_*`, `chinamarket_proxy_health_score`, `chinamarket_circuit_state`
- [ ] 3 dashboards JSON provisionados + datasources + 8 regras de alerta com contact points Telegram/Slack
- [ ] Seq signals/queries versionados em `ops/seq/` e `make seq-import`
- [ ] Health endpoints nos workers e `healthcheck` no Compose
- [ ] Testes listados verdes; `ops/README.md` com screenshots dos dashboards

## Riscos e observações

- **Cardinalidade**: `proxy_id` (≤ 30) e `step` (≤ 12) são seguros; **nunca** usar `url`, `order_id` ou `external_id` como tag de métrica — só em spans/logs.
- **Blazor Server gera muito tráfego `/_blazor`**: filtrado na instrumentação ASP.NET Core para não poluir traces.
- **Tempo em VPS de 8 GB**: limitar retenção a 7 dias (`compactor.block_retention: 168h`) e sampler 25% em produção; Prometheus 30 dias cabe em < 2 GB no volume previsto.
- **Segredos do Grafana Alerting** (webhook Slack, token Telegram) vêm por env e nunca no YAML commitado (06-06).
- **Métrica `scrape_success_rate` depende de `outcome` correto** em `ScrapeItems`: parser que lança exceção deve contar `failed`, bloqueio `blocked` — revisar `ScraperBase` ao implementar.

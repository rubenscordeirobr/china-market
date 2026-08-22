# 06 — ProductMatchingEngine, Consumer `MatchRequested` e Worker.Matching

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-04 (MassTransit/filas), 00-05 (Hangfire), 02-05 (MarginCalculator), 03-01, 03-02, 03-03, 03-04, 03-05 |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Orquestrar os cinco estágios do funil (§3.2) em `ProductMatchingEngine`, consumir `MatchRequested` da fila `match`, gravar resultados em `product_match` (`auto` / `review` / `rejected`), disparar `OpportunityRecalcRequested` para os matches aceitos e expor métricas de funil e custo. Decidir onde o consumer roda.

## Contexto

§1: fila `match` no RabbitMQ; `ChinaMarket.Matching` é "usado pela Web e pelo Worker". §3.2: funil Normalização → Queries → Scraper → pgvector ≥ 0.80 → Filtro → LLM → `auto` (≥ 0.90) / `review` (0.70–0.89) / rejeitado. §3.3: esqueleto `ProductMatchingEngine`. §2.2: `product_match` com `UNIQUE (supplier_product_id, marketplace_listing_id)`, `status`, `method`, `llm_rationale JSONB`. §7: "cada worker consome 1 fila; escalar horizontalmente por réplica". §9: "~5% dos pares chegam ao LLM; cache 30 dias".

### Decisão: novo projeto `ChinaMarket.Worker.Matching`

Alternativa considerada: hospedar o consumer no `Worker.Marketplace`. **Rejeitada** porque (a) o Worker.Marketplace carrega Playwright/Chromium (imagem pesada, memória alta) e é limitado por rate limit de sites, enquanto o matching é CPU/IO-bound de API e escala por outro critério; (b) §7 prescreve 1 fila por worker; (c) um bloqueio anti-bot (circuit breaker, §5) pararia o matching junto. Custo da decisão: um `Program.cs` de ~40 linhas e um serviço a mais no Compose. O Hangfire continua no Web (00-05); o worker só consome RabbitMQ. O `ProductMatchingEngine` também é registrado no Web para o botão "Re-avaliar match" (Fase 4).

## Escopo

**Dentro**
- `MatchRequested`, `MatchCompleted`, `OpportunityRecalcRequested` (Core/Messaging).
- `ProductMatchingEngine` (código completo), `MatchResult`, `MatchPersistence`.
- `MatchRequestedConsumer` (MassTransit), `ScrapeCompletedConsumer` (re-dispara match correlacionado).
- Projeto `src/ChinaMarket.Worker.Matching` + Dockerfile + serviço no Compose.
- `MatchSchedulerJob` (Hangfire, no Web): enfileira `MatchRequested` para produtos novos/alterados.
- Métricas do funil.

**Fora**
- UI de revisão (03-07), retreino (03-08), cálculo da oportunidade em si (`OpportunityRecalcRequested` é consumido pelo serviço de 02-05/04-xx).

## Tarefas

### 1. Mensagens — `src/ChinaMarket.Core/Messaging/`

```csharp
public sealed record MatchRequested(long SupplierProductId, MatchTrigger Trigger, DateTimeOffset RequestedAt);
public enum MatchTrigger { NewProduct, ProductUpdated, ScrapeCompleted, Manual, Scheduled }
public sealed record MatchCompleted(long SupplierProductId, int Candidates, int PassedRules, int Judged, int Auto, int Review, int Rejected, decimal EstimatedCostUsd);
public sealed record OpportunityRecalcRequested(long ProductMatchId, string Reason);
```

Configuração MassTransit (00-04): endpoint `match` com `PrefetchCount = 8`, retry `Intervals(5s, 30s, 2m)`, DLQ `match_error`.

### 2. Entidade e enum (confirmar em 00-03)

`ProductMatch { Id, SupplierProductId, MarketplaceListingId, SimilarityScore, LlmConfidence, Status (MatchStatus: Auto|Confirmed|Rejected|Review), Method, LlmRationale (string JSON), ReviewedBy, CreatedAt, UpdatedAt }`. Adicionar `UpdatedAt` se ausente (migration `AddProductMatchUpdatedAt`, agente dotnet-core-data).

### 3. Resultado interno — `Pipeline/MatchResult.cs`

```csharp
public sealed record MatchResult(
    long ListingId, double Similarity, RuleResult Rule, MatchVerdict? Verdict, MatchStatus Status, bool VerdictFromCache)
{
    public string RationaleJson => JsonSerializer.Serialize(new
    {
        rule = new { code = Rule.Code.ToString(), detail = Rule.Detail, matched_attributes = Rule.MatchedAttributes },
        llm = Verdict is null ? null : new { Verdict.IsSameProduct, Verdict.Confidence, Verdict.Differences, Verdict.Rationale },
        from_cache = VerdictFromCache
    }, JsonOpts.Default);
}

public sealed record MatchRunSummary(int Candidates, int PassedRules, int Judged, int Auto, int Review, int Rejected, int InputTokens, int OutputTokens)
{
    public decimal EstimatedCostUsd => (InputTokens * 0.15m + OutputTokens * 0.60m) / 1_000_000m;
}
```

### 4. Engine — `Pipeline/ProductMatchingEngine.cs`

```csharp
public sealed class ProductMatchingEngine(
    IDbContextFactory<AppDbContext> factory,
    ITitleNormalizer normalizer,
    IQueryGenerator queries,
    MarketplaceSearchDispatcher dispatcher,
    VectorSearchService vectors,
    IAttributeRuleFilter rules,
    IMatchJudge judge,
    MarginCalculator margin,
    IFxRateProvider fx,
    IPublishEndpoint bus,                     // com EF Outbox (00-04) é transacional dentro do consumer
    IOptions<MatchingOptions> options,
    ILogger<ProductMatchingEngine> log)
{
    public async Task<MatchRunSummary> MatchAsync(long supplierProductId, MatchTrigger trigger, CancellationToken ct)
    {
        using var activity = MatchingTelemetry.Source.StartActivity("match.product");
        activity?.SetTag("supplier_product_id", supplierProductId);
        var o = options.Value;

        // 0. carrega o produto (sem tracking) + custo landed
        SupplierProductSnapshot sp;
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            sp = await db.SupplierProducts.AsNoTracking().Where(p => p.Id == supplierProductId)
                .Select(p => new SupplierProductSnapshot(p.Id, p.TitleRaw, p.ImageUrl, p.CurrentPriceOrig, p.Currency,
                                                         p.ShippingEstimateBrl, p.WeightKg, p.Moq, p.TitleEmbedding))
                .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException($"supplier_product {supplierProductId} não existe");
        }
        var rate = await fx.GetAsync(sp.Currency, ct);
        var landed = margin.LandedCost(sp.CurrentPriceOrig, rate, sp.ShippingEstimateBrl, sp.WeightKg, sp.Moq);

        // 1. normalização
        var norm = normalizer.Normalize(sp.TitleRaw);

        // 2. queries → scrape direcionado (assíncrono; não bloqueia)
        if (trigger is MatchTrigger.NewProduct or MatchTrigger.ProductUpdated or MatchTrigger.Manual)
        {
            var qs = await queries.GenerateAsync(sp.Id, norm, ct);
            await dispatcher.DispatchAsync(sp.Id, qs, ct);
        }

        // 3. recuperação vetorial (usa o vetor persistido; se faltar, gera agora)
        var vec = sp.TitleEmbedding ?? await vectors.EmbedAsync(norm.Text.Length > 0 ? norm.Text : sp.TitleRaw, ct);
        var candidates = await vectors.NearestListingsAsync(vec, ct: ct);
        MatchingMetrics.Candidates.Record(candidates.Count);

        var results = new List<MatchResult>(candidates.Count);
        int judged = 0, inTok = 0, outTok = 0;

        foreach (var c in candidates)
        {
            // 4. filtro determinístico
            var rule = rules.Evaluate(norm, c, landed);
            MatchingMetrics.RuleFilter.Add(1, new("result", rule.Passes ? "pass" : "fail"), new("code", rule.Code.ToString()));
            if (!rule.Passes)
            {
                results.Add(new(c.Id, c.Similarity, rule, null, MatchStatus.Rejected, false));
                continue;
            }
            if (judged >= o.MaxLlmPairsPerProduct)
            {
                log.LogInformation("Limite de {Max} pares LLM atingido para sp={Sp}; listing {L} fica para próxima rodada", o.MaxLlmPairsPerProduct, sp.Id, c.Id);
                break;
            }

            // 5. LLM juiz
            var outcome = await judge.JudgeAsync(new JudgeInput(sp.TitleRaw, norm.AttributesJson, sp.ImageUrl,
                c.TitleRaw, c.AttributesJson, c.ImageUrl, landed, c.CurrentPriceBrl), ct);
            judged++; inTok += outcome.InputTokens; outTok += outcome.OutputTokens;

            var v = outcome.Verdict;
            var status = v.IsSameProduct && v.Confidence >= o.AutoThreshold ? MatchStatus.Auto
                       : v.IsSameProduct && v.Confidence >= o.ReviewThreshold ? MatchStatus.Review
                       : MatchStatus.Rejected;
            results.Add(new(c.Id, c.Similarity, rule, v, status, outcome.FromCache));
        }

        var summary = await PersistAsync(sp.Id, results, judged, inTok, outTok, ct);
        log.LogInformation("Match sp={Sp}: {Cand} candidatos, {Pass} passaram regras, {Judged} julgados, {Auto} auto, {Review} review, custo≈US${Cost:F4}",
            sp.Id, summary.Candidates, summary.PassedRules, summary.Judged, summary.Auto, summary.Review, summary.EstimatedCostUsd);
        return summary;
    }

    private async Task<MatchRunSummary> PersistAsync(long spId, List<MatchResult> results, int judged, int inTok, int outTok, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var listingIds = results.Select(r => r.ListingId).ToList();
        var existing = await db.ProductMatches
            .Where(m => m.SupplierProductId == spId && listingIds.Contains(m.MarketplaceListingId))
            .ToDictionaryAsync(m => m.MarketplaceListingId, ct);

        var recalc = new List<long>();
        foreach (var r in results)
        {
            if (existing.TryGetValue(r.ListingId, out var m))
            {
                // nunca sobrescreve decisão humana
                if (m.Status is MatchStatus.Confirmed || (m.Status is MatchStatus.Rejected && m.ReviewedBy is not null)) continue;
                m.SimilarityScore = (decimal)r.Similarity;
                m.LlmConfidence = r.Verdict is null ? null : (decimal)r.Verdict.Confidence;
                m.Status = r.Status;
                m.Method = r.Verdict is null ? "embedding+rules" : "embedding+llm";
                m.LlmRationale = r.RationaleJson;
                m.UpdatedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                m = new ProductMatch
                {
                    SupplierProductId = spId, MarketplaceListingId = r.ListingId,
                    SimilarityScore = (decimal)r.Similarity,
                    LlmConfidence = r.Verdict is null ? null : (decimal)r.Verdict.Confidence,
                    Status = r.Status, Method = r.Verdict is null ? "embedding+rules" : "embedding+llm",
                    LlmRationale = r.RationaleJson, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
                };
                db.ProductMatches.Add(m);
            }
            if (r.Status is MatchStatus.Auto or MatchStatus.Review) recalc.Add(r.ListingId);
        }
        await db.SaveChangesAsync(ct);

        // publica recalc após commit, com os ids reais
        var ids = await db.ProductMatches.Where(m => m.SupplierProductId == spId && recalc.Contains(m.MarketplaceListingId))
            .Select(m => m.Id).ToListAsync(ct);
        foreach (var id in ids) await bus.Publish(new OpportunityRecalcRequested(id, "match"), ct);

        var s = new MatchRunSummary(results.Count, results.Count(r => r.Rule.Passes), judged,
            results.Count(r => r.Status == MatchStatus.Auto), results.Count(r => r.Status == MatchStatus.Review),
            results.Count(r => r.Status == MatchStatus.Rejected), inTok, outTok);
        MatchingMetrics.RecordRun(s);
        return s;
    }
}

public sealed record SupplierProductSnapshot(long Id, string TitleRaw, string? ImageUrl, decimal CurrentPriceOrig, string Currency,
    decimal? ShippingEstimateBrl, decimal? WeightKg, int Moq, Pgvector.Vector? TitleEmbedding);
```

Publicação: com o **MassTransit EF Outbox** (`AddEntityFrameworkOutbox<AppDbContext>` + `UseEntityFrameworkOutbox` no endpoint, 00-04), o `IPublishEndpoint` resolvido no escopo do consumer grava na tabela de outbox e entrega após o commit do consumer. Sem outbox, o `bus.Publish` após `SaveChangesAsync` tem janela mínima de inconsistência, aceitável porque o recalc é idempotente. Escolha padrão: Outbox.

### 5. Consumers — `src/ChinaMarket.Worker.Matching/Consumers/`

```csharp
public sealed class MatchRequestedConsumer(ProductMatchingEngine engine, IPublishEndpoint bus, ILogger<MatchRequestedConsumer> log)
    : IConsumer<MatchRequested>
{
    public async Task Consume(ConsumeContext<MatchRequested> ctx)
    {
        var m = ctx.Message;
        var s = await engine.MatchAsync(m.SupplierProductId, m.Trigger, ctx.CancellationToken);
        await bus.Publish(new MatchCompleted(m.SupplierProductId, s.Candidates, s.PassedRules, s.Judged, s.Auto, s.Review, s.Rejected, s.EstimatedCostUsd), ctx.CancellationToken);
    }
}

public sealed class MatchRequestedConsumerDefinition : ConsumerDefinition<MatchRequestedConsumer>
{
    public MatchRequestedConsumerDefinition() { EndpointName = "match"; ConcurrentMessageLimit = 4; }
    protected override void ConfigureConsumer(IReceiveEndpointConfigurator e, IConsumerConfigurator<MatchRequestedConsumer> c, IRegistrationContext ctx)
    {
        e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)));
        e.UseEntityFrameworkOutbox<AppDbContext>(ctx);
    }
}

/// Quando um scrape de busca correlacionado termina, reprocessa o produto com os novos listings (sem novo dispatch).
public sealed class ScrapeCompletedConsumer(IPublishEndpoint bus) : IConsumer<ScrapeCompleted>
{
    public Task Consume(ConsumeContext<ScrapeCompleted> ctx) =>
        ctx.Message.CorrelationSupplierProductId is { } sp && ctx.Message.ItemsUpserted > 0
            ? bus.Publish(new MatchRequested(sp, MatchTrigger.ScrapeCompleted, DateTimeOffset.UtcNow), ctx.CancellationToken)
            : Task.CompletedTask;
}
```

Deduplicação de `MatchRequested` em rajada (mesmo produto, 2 plataformas × N queries concluindo em segundos): `IDistributedCache` chave `match:debounce:{sp}` TTL 60 s no consumer — se existir, `return` (a próxima mensagem dentro de 60 s é descartada; a última sempre chega porque o TTL expira).

### 6. Worker — `src/ChinaMarket.Worker.Matching/Program.cs`

```csharp
var builder = Host.CreateApplicationBuilder(args);
var cs = builder.Configuration.GetConnectionString("Postgres")!;
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(cs, n => n.UseVector()).UseSnakeCaseNamingConvention());
builder.Services.AddStackExchangeRedisCache(o => o.Configuration = builder.Configuration.GetConnectionString("Redis"));
builder.Services.AddCoreServices(builder.Configuration);          // MarginCalculator, IFxRateProvider (02-04/02-05)
builder.Services.AddTitleNormalization().AddEmbeddings(builder.Configuration).AddQueryGeneration(builder.Configuration)
                .AddRuleFilter(builder.Configuration).AddMatchJudge(builder.Configuration);
builder.Services.AddScoped<ProductMatchingEngine>();
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<MatchRequestedConsumer, MatchRequestedConsumerDefinition>();
    x.AddConsumer<ScrapeCompletedConsumer>();
    x.AddEntityFrameworkOutbox<AppDbContext>(o => { o.UsePostgres(); o.UseBusOutbox(); });
    x.UsingRabbitMq((ctx, cfg) => { cfg.Host(builder.Configuration.GetConnectionString("RabbitMq")); cfg.ConfigureEndpoints(ctx); });
});
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("ChinaMarket.Matching")).WithTracing(t => t.AddSource("ChinaMarket.Matching"));
builder.Services.AddSerilog((sp, lc) => lc.ReadFrom.Configuration(builder.Configuration).WriteTo.Seq(builder.Configuration["Seq:Url"]!));
await builder.Build().RunAsync();
```

`Dockerfile`: `mcr.microsoft.com/dotnet/aspnet:10.0` (sem Playwright). Compose: serviço `worker-matching`, `depends_on: postgres, redis, rabbitmq`, `deploy.replicas: 1`.

### 7. Scheduler (Web, Hangfire) — `ChinaMarket.Web/Jobs/MatchSchedulerJob.cs`

```csharp
public sealed class MatchSchedulerJob(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus)
{
    [DisableConcurrentExecution(300)]
    public async Task RunAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = DateTimeOffset.UtcNow.AddHours(-6);
        var ids = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.Status == "active" && p.TitleEmbedding != null &&
                        (!db.ProductMatches.Any(m => m.SupplierProductId == p.Id) || p.LastScrapedAt >= since))
            .OrderByDescending(p => p.LastScrapedAt).Select(p => p.Id).Take(500).ToListAsync(ct);
        foreach (var id in ids)
            await bus.Publish(new MatchRequested(id, MatchTrigger.Scheduled, DateTimeOffset.UtcNow), ct);
    }
}
// Program.cs: RecurringJob.AddOrUpdate<MatchSchedulerJob>("match-scheduler", j => j.RunAsync(CancellationToken.None), "15 */6 * * *");
```

### 8. Métricas — `MatchingMetrics.cs`

| Métrica | Tipo | Tags |
|---|---|---|
| `match_runs_total` | counter | trigger |
| `match_candidates` | histogram | — |
| `match_rule_filter_total` | counter | result, code |
| `match_llm_share` | histogram (judged/candidates) | — |
| `match_status_total` | counter | status |
| `match_llm_cost_usd_total` | counter | — |
| `match_run_duration_ms` | histogram | — |

## Critérios de aceite

- **Given** produto com vetor, 5 candidatos (2 falham no filtro, 3 passam) e juiz fake retornando 0.95 / 0.80 / 0.40 **When** `MatchAsync` **Then** `product_match` tem 5 linhas: 1 `auto`, 1 `review`, 3 `rejected`; `llm_rationale.rule.code` preenchido nas 5; exatamente 3 chamadas ao juiz; 2 `OpportunityRecalcRequested` publicados.
- **Given** match existente com `status = confirmed` **When** nova rodada classifica como `rejected` **Then** a linha não muda.
- **Given** `MaxLlmPairsPerProduct = 2` e 4 candidatos aprovados no filtro **Then** apenas 2 julgados; log informa os restantes.
- **Given** `MatchRequested` publicado na fila **When** worker ativo **Then** `MatchCompleted` publicado em ≤ 30 s (Testcontainers RabbitMQ ou `InMemoryTestHarness`).
- **Given** 3 `ScrapeCompleted` correlacionados ao mesmo produto em 10 s **Then** apenas 1 `MatchAsync` executado (debounce).
- **Given** exceção no juiz (timeout) **Then** mensagem vai para retry e, após 3 falhas, para `match_error` (DLQ) sem perder linhas já persistidas de rodadas anteriores.
- Métrica `match_llm_share` média < 0.35 no conjunto de fixtures (meta do funil: a maioria rejeitada antes do LLM).

## Testes

- `ProductMatchingEngineTests` (`Category=Matching`) — Testcontainers pgvector + fakes (`FakeEmbeddingGenerator`, `FakeChatClient`, `FakeFxRateProvider`), `InMemoryTestHarness` do MassTransit para assertar publicações; cenários dos critérios acima; teste de idempotência (rodar 2× não duplica linhas — `UNIQUE` respeitado).
- `MatchRequestedConsumerTests` — harness com consumer real e engine com mocks (NSubstitute), verifica `MatchCompleted`.
- `MatchSchedulerJobTests` — SQLite in-memory não suporta `vector`; usar Testcontainers ou filtrar por `TitleEmbedding != null` via `EF.Functions` abstraída. Decisão: Testcontainers.
- Teste de contrato JSON do `RationaleJson` (snapshot).

## Definition of Done

- [ ] `dotnet build` da solução inclui `ChinaMarket.Worker.Matching`; imagem Docker gerada no CI.
- [ ] `docker compose up` sobe `worker-matching`; publicar `MatchRequested` manualmente (RabbitMQ UI) gera linhas em `product_match`.
- [ ] Testes `Category=Matching` verdes.
- [ ] `match-scheduler` recorrente no Hangfire; `MatchTrigger.Manual` acionável por `ProductMatchingEngine` no Web (serviço registrado).
- [ ] Dashboard Grafana/Seq com as 7 métricas (painel "Funil de Match").
- [ ] README do worker descreve variáveis de ambiente (`OpenAI__ApiKey`, `ConnectionStrings__*`, `Matching__*`).

## Riscos e observações

- **Custo descontrolado** em rajadas (muitos produtos novos): `MaxLlmPairsPerProduct`, debounce, cache de veredito e `ConcurrentMessageLimit = 4` limitam a ~4 chamadas LLM simultâneas; alarme quando `match_llm_cost_usd_total` > orçamento diário (Fase 6).
- **Listings ainda não scrapeados** na 1ª rodada: o produto é reprocessado via `ScrapeCompleted`; aceitar que a 1ª rodada pode gerar 0 candidatos.
- **Outbox** exige migration das tabelas do MassTransit (00-04); se ausente, publicar após `SaveChanges` e aceitar pequena janela de inconsistência (recalc é idempotente).
- **Sobrescrita de `review`**: uma nova rodada pode mudar `review → rejected` antes do humano ver; aceitável, pois o humano só vê o estado atual. Confirmações humanas são imutáveis pelo engine.

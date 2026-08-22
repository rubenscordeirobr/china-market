# 02-04 — Worker.Marketplace: pipeline de coleta (ML + Shopee)

| Campo | Valor |
|---|---|
| Fase | 02 — Benchmark |
| Agente | playwright-scraper |
| Depende de | 00-03 (entidades), 00-04 (MassTransit/`ScrapeRequested`), 00-05 (Hangfire), 01-05 (Worker.Supplier como modelo de consumer/upsert), 01-06 (price_history), 02-01, 02-02, 02-03 |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Implementar `src/ChinaMarket.Worker.Marketplace/` como Worker Service que consome `ScrapeRequested` da fila `scrape.marketplace`, gera queries (por categoria via `category.keywords` e por `supplier_product` via título normalizado simples), chama o cliente/scraper correto por plataforma, faz **upsert** de `seller` e `marketplace_listing`, insere `price_history`, mantém `scrape_run` e publica `ScrapeRunUpdated` no Redis Pub/Sub para o `ScrapeHub`.

## Contexto

- `docs/arquitetura.md` §1: Workers compartilham banco e fila; eventos de progresso via Redis Pub/Sub → `BackgroundService` no Blazor → `IHubContext<ScrapeHub>`.
- §1.1 Marketplace Scraper: "Busca por palavras-chave, extrai top anúncios, preço, vendidos, reputação, frete grátis"; Scheduler: "marketplaces a cada 12h".
- §2.2: `marketplace_listing UNIQUE (platform_id, external_id)`, `seller UNIQUE (platform_id, external_id)`, `price_history` hypertable, `scrape_job`/`scrape_run`.
- §3.2 estágio 2: geração de queries `{tipo_produto} {modelo} {atributo_chave}` — nesta fase usa-se uma normalização **simples**; a versão completa vem na Fase 3 (`ChinaMarket.Matching`).
- Agente `playwright-scraper`: "Workers consomem `ScrapeRequested` via MassTransit com `PrefetchCount = 1` e gravam direto no `AppDbContext` (`IDbContextFactory`), fazendo upsert por `(platform_id, external_id)` e inserindo `price_history` a cada captura".

## Escopo

**Dentro**
- `Program.cs` do worker, consumer `MarketplaceScrapeConsumer`, `QueryGenerator`, `MarketplaceUpsertService`, `ScrapeRunTracker`, publisher `ScrapeRunUpdated`.
- Hangfire job no Web (`MarketplaceScrapeScheduler`) que publica `ScrapeRequested` para cada `scrape_job` de tipo `marketplace` habilitado (cron 12 h por padrão).
- Dockerfile e entrada no `docker-compose.yml` (perfil `workers`).

**Fora**
- Embeddings/match (Fase 3), telas (02-07/Fase 4), cálculo de oportunidade (02-07).

## Tarefas

### 1. Mensagens (Core — já existentes de 00-04; estender se necessário)

`src/ChinaMarket.Core/Messaging/ScrapeRequested.cs`
```csharp
public sealed record ScrapeRequested(
    long ScrapeRunId, int ScrapeJobId, PlatformCode Platform, ScrapeKind Kind,   // Kind: Supplier | Marketplace
    int? CategoryId, long? SupplierProductId, string[]? Queries, int MaxItems = 300, int MaxPagesPerQuery = 3);

public sealed record ScrapeRunUpdated(long ScrapeRunId, string Status, int ItemsFound, int ItemsFailed, int BlocksDetected, string? Message);
```

### 2. Program.cs do worker

`src/ChinaMarket.Worker.Marketplace/Program.cs`
```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilogSeq(builder.Configuration);
builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseNpgsql(cs, n => n.UseVector()).UseSnakeCaseNamingConvention());
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(builder.Configuration.GetConnectionString("Redis")!));
builder.Services.AddDataProtection().PersistKeysToDbContext<AppDbContext>().SetApplicationName("ChinaMarket");
builder.Services.AddScrapingCore(builder.Configuration)      // SessionManager, throttle, BlockDetector, selectors
                .AddMercadoLivreApi().AddMercadoLivreScraper().AddShopeeScraper();
builder.Services.AddScoped<QueryGenerator>();
builder.Services.AddScoped<MarketplaceUpsertService>();
builder.Services.AddScoped<ScrapeRunTracker>();
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<MarketplaceScrapeConsumer>(c => c.UseConcurrentMessageLimit(1));
    x.UsingRabbitMq((ctx, cfg) =>
    {
        cfg.Host(builder.Configuration["RabbitMq:Host"]);
        cfg.ReceiveEndpoint("scrape.marketplace", e =>
        {
            e.PrefetchCount = 1;
            e.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10))
                                    .Ignore<QuotaExceededException>().Ignore<SessionExpiredException>());
            e.ConfigureConsumer<MarketplaceScrapeConsumer>(ctx);
        });
    });
});
await builder.Build().RunAsync();
```

### 3. Geração de queries

`src/ChinaMarket.Worker.Marketplace/Pipeline/QueryGenerator.cs`
```csharp
public sealed class QueryGenerator(IDbContextFactory<AppDbContext> factory)
{
    private static readonly HashSet<string> Stop = ["frete", "gratis", "grátis", "promocao", "promoção", "original", "novo", "hot", "sale",
        "2024", "2025", "2026", "oferta", "envio", "imediato", "barato", "top", "qualidade", "premium", "kit"];

    public async Task<IReadOnlyList<string>> ForAsync(ScrapeRequested msg, CancellationToken ct)
    {
        if (msg.Queries is { Length: > 0 }) return msg.Queries;
        await using var db = await factory.CreateDbContextAsync(ct);

        if (msg.CategoryId is { } cid)
        {
            var kw = await db.Categories.AsNoTracking().Where(c => c.Id == cid).Select(c => c.Keywords).FirstAsync(ct); // jsonb string[]
            return kw.Select(Clean).Distinct().ToList();
        }
        if (msg.SupplierProductId is { } spid)
        {
            var title = await db.SupplierProducts.AsNoTracking().Where(p => p.Id == spid).Select(p => p.TitleNormalized ?? p.TitleRaw).FirstAsync(ct);
            return [SimpleQuery(title)];
        }
        throw new InvalidOperationException("ScrapeRequested sem CategoryId, SupplierProductId ou Queries");
    }

    // Normalização simples da fase 2: minúsculas, sem acento, sem stopwords de marketing, primeiras 6 palavras
    internal static string SimpleQuery(string title)
    {
        var s = title.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        s = new string(s.Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray());
        s = Regex.Replace(s, @"[^a-z0-9\s\.]", " ");
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stop.Contains(w) && w.Length > 1).Take(6);
        return string.Join(' ', words);
    }
    private static string Clean(string k) => SimpleQuery(k);
}
```
Exemplo: `"Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift"` → `"drone e88 pro 4k hd dual"`.

### 4. Consumer

`src/ChinaMarket.Worker.Marketplace/Consumers/MarketplaceScrapeConsumer.cs`
```csharp
public sealed class MarketplaceScrapeConsumer(QueryGenerator queries, MarketplaceUpsertService upsert, ScrapeRunTracker tracker,
    IMercadoLivreApiClient mlApi, MercadoLivreSourceResolver mlResolver, IMercadoLivreScraper mlScraper,
    IShopeeScraper shopee, IOptions<MercadoLivreOptions> mlOpt, ILogger<MarketplaceScrapeConsumer> log) : IConsumer<ScrapeRequested>
{
    public async Task Consume(ConsumeContext<ScrapeRequested> ctx)
    {
        var msg = ctx.Message; var ct = ctx.CancellationToken;
        if (msg.Kind != ScrapeKind.Marketplace) return;
        if (!await tracker.TryStartAsync(msg.ScrapeRunId, ct)) { log.LogInformation("run {Run} já processado", msg.ScrapeRunId); return; } // idempotência

        int found = 0, failed = 0, blocks = 0;
        try
        {
            var qs = await queries.ForAsync(msg, ct);
            foreach (var q in qs)
            {
                if (found >= msg.MaxItems) break;
                try
                {
                    var batch = msg.Platform switch
                    {
                        PlatformCode.MercadoLivre => await CollectMlAsync(q, msg, ct),
                        PlatformCode.Shopee       => await shopee.SearchAsync(q, ct),
                        _ => throw new NotSupportedException(msg.Platform.ToString())
                    };
                    var (ok, err) = await upsert.UpsertBatchAsync(batch, q, ct);
                    found += ok; failed += err;
                    await tracker.ProgressAsync(msg.ScrapeRunId, found, failed, blocks, $"query '{q}' concluída", ct);
                }
                catch (BlockedException ex) { blocks++; failed++; log.LogWarning(ex, "bloqueio em {Q}", q); if (blocks >= 3) throw; }
                catch (QuotaExceededException) { await tracker.FinishAsync(msg.ScrapeRunId, "PartialQuota", found, failed, blocks, "quota diária Shopee atingida", ct); return; }
            }
            await tracker.FinishAsync(msg.ScrapeRunId, "Succeeded", found, failed, blocks, null, ct);
        }
        catch (Exception ex)
        {
            await tracker.FinishAsync(msg.ScrapeRunId, "Failed", found, failed, blocks, ex.Message, ct);
            throw;                                                 // MassTransit retry / DLQ
        }
    }

    private async Task<IReadOnlyList<MarketplaceListingDto>> CollectMlAsync(string q, ScrapeRequested msg, CancellationToken ct)
    {
        var ids = new List<string>();
        await foreach (var hit in mlApi.SearchAsync(q, ct).WithCancellation(ct)) { ids.Add(hit.Id); if (ids.Count >= msg.MaxItems) break; }
        var items = await mlApi.GetItemsAsync(ids, ct);
        var list = new List<MarketplaceListingDto>(items.Count);
        foreach (var it in items) list.Add(await mlResolver.ResolveAsync(it, ct));   // fallback por item (02-02)
        return list;
    }
}
```

### 5. Upsert + price_history + seller

`src/ChinaMarket.Worker.Marketplace/Pipeline/MarketplaceUpsertService.cs`
```csharp
public sealed class MarketplaceUpsertService(IDbContextFactory<AppDbContext> factory, IMercadoLivreApiClient mlApi, TimeProvider clock)
{
    public async Task<(int Ok, int Failed)> UpsertBatchAsync(IReadOnlyList<MarketplaceListingDto> batch, string query, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var platformId = await db.Platforms.Where(p => p.Code == batch[0].Platform).Select(p => p.Id).FirstAsync(ct);
        var extIds = batch.Select(b => b.ExternalId).ToArray();
        var existing = await db.MarketplaceListings.Where(l => l.PlatformId == platformId && extIds.Contains(l.ExternalId)).ToDictionaryAsync(l => l.ExternalId, ct);
        var sellerIds = batch.Select(b => b.SellerExternalId).Distinct().ToArray();
        var sellers = await db.Sellers.Where(s => s.PlatformId == platformId && sellerIds.Contains(s.ExternalId)).ToDictionaryAsync(s => s.ExternalId, ct);

        int ok = 0, failed = 0; var now = clock.GetUtcNow();
        foreach (var dto in batch)
        {
            try
            {
                if (!sellers.TryGetValue(dto.SellerExternalId, out var seller))
                {
                    seller = new Seller { PlatformId = platformId, ExternalId = dto.SellerExternalId, UpdatedAt = now };
                    db.Sellers.Add(seller); sellers[dto.SellerExternalId] = seller;
                    await EnrichSellerAsync(seller, dto.Platform, ct);        // 1 chamada por vendedor novo
                }
                if (!existing.TryGetValue(dto.ExternalId, out var l))
                {
                    l = new MarketplaceListing { PlatformId = platformId, ExternalId = dto.ExternalId };
                    db.MarketplaceListings.Add(l); existing[dto.ExternalId] = l;
                }
                l.Seller = seller; l.Url = dto.Url; l.TitleRaw = dto.TitleRaw; l.TitleNormalized = QueryGenerator.SimpleQuery(dto.TitleRaw);
                l.CurrentPriceBrl = dto.PriceBrl; l.SoldCount = dto.SoldCount ?? l.SoldCount; l.Rating = dto.Rating ?? l.Rating;
                l.FreeShipping = dto.FreeShipping; l.ListingType = dto.ListingType ?? l.ListingType; l.ImageUrl = dto.ImageUrl ?? l.ImageUrl;
                l.Attributes = MergeAttributes(l.Attributes, dto.Attributes, query); l.LastScrapedAt = now;

                db.PriceHistories.Add(new PriceHistory { EntityType = "marketplace_listing", Entity = l, Price = dto.PriceBrl, Currency = "BRL",
                                                         PriceBrl = dto.PriceBrl, FxRate = 1m, SoldCount = dto.SoldCount, CapturedAt = now });
                ok++;
            }
            catch (Exception) { failed++; }
        }
        await db.SaveChangesAsync(ct);            // PriceHistory.Entity resolve o id após insert (shadow FK por entity_id)
        return (ok, failed);
    }

    private async Task EnrichSellerAsync(Seller s, PlatformCode platform, CancellationToken ct)
    {
        if (platform != PlatformCode.MercadoLivre || !long.TryParse(s.ExternalId, out var id)) return;
        var u = await mlApi.GetSellerAsync(id, ct); if (u is null) return;
        var dto = MercadoLivreMapper.ToSeller(u);
        s.Name = dto.Name; s.Rating = dto.Rating; s.ReviewsCount = dto.ReviewsCount; s.SalesCount = dto.SalesCount;
    }
}
```
Observação: como `price_history.entity_id` é polimórfico (sem FK), o `PriceHistory` deve ser adicionado **após** `SaveChangesAsync` dos listings novos, ou em duas fases (salvar listings → montar histories com `l.Id` → salvar). Implementar em duas fases; o trecho acima é ilustrativo.

### 6. Tracker + Pub/Sub

`Pipeline/ScrapeRunTracker.cs`: `TryStartAsync` faz `UPDATE scrape_run SET status='Running', started_at=now() WHERE id=@id AND status='Queued'` via `ExecuteUpdateAsync` e retorna `rows == 1`; `ProgressAsync`/`FinishAsync` atualizam `items_found/items_failed/blocks_detected/finished_at/error` e publicam `ScrapeRunUpdated` serializado em JSON no canal Redis `scrapes:progress` (`ISubscriber.PublishAsync`). O `ScrapeProgressBroadcaster` (BackgroundService no Web, mesmo padrão do `OrderProgressBroadcaster`) repassa ao `ScrapeHub`.

### 7. Scheduler no Web

`src/ChinaMarket.Web/Jobs/MarketplaceScrapeScheduler.cs` — `RecurringJob.AddOrUpdate<MarketplaceScrapeScheduler>("marketplace-scrape", j => j.EnqueueAllAsync(CancellationToken.None), "0 */12 * * *")`: para cada `scrape_job` (`job_type='marketplace'`, `enabled`) cria `scrape_run` (`Queued`) e publica `ScrapeRequested`. Segundo job `"marketplace-by-supplier"` diário: para `supplier_product` ativos sem listing scrapeado nos últimos 3 dias (`NOT EXISTS product_match` ou `last_scraped_at < now()-3d`), publica mensagens com `SupplierProductId` em lotes de 50 e `MaxItems=50`.

Seed de `scrape_job` (migration de dados): `MERCADOLIVRE × categorias do grupo mobile_acc`, `SHOPEE × mesmas categorias`, `params = {"maxItems":300}`.

## Critérios de aceite

- **Given** `ScrapeRequested(Platform=MercadoLivre, CategoryId=1)` com keywords `["fone tws","carregador turbo"]` **When** consumido **Then** 2 queries executadas, listings com `platform_id` do ML upsertados, 1 linha de `price_history` por listing, `scrape_run.status='Succeeded'` e `items_found` = nº de listings.
- **Given** listing já existente com mesmo `(platform_id, external_id)` **When** novo scrape **Then** não há duplicata; `current_price_brl` atualizado; nova `price_history`.
- **Given** `SoldCount=null` no DTO **Then** `sold_count` anterior é preservado.
- **Given** mesma mensagem entregue 2× **Then** segunda é ignorada (`TryStartAsync=false`).
- **Given** 3 `BlockedException` na mesma run **Then** run `Failed`, `blocks_detected=3`, exceção propagada para retry do MassTransit.
- **Given** `QuotaExceededException` (Shopee) **Then** run `PartialQuota`, sem retry.
- **Given** progresso de run **Then** mensagem em `scrapes:progress` e `ScrapeHub` recebe `ScrapeRunUpdated` (teste de integração com Redis).

## Testes

- `QueryGeneratorTests`: `SimpleQuery_RemovesAccentsAndStopwords`, `SimpleQuery_MaxSixWords`, `ForAsync_UsesCategoryKeywords` (Testcontainers PostgreSQL com `Keywords` como JSON string).
- `MarketplaceUpsertServiceTests` (Testcontainers Postgres — precisa de `jsonb`/hypertable): `InsertsNewListingAndSeller`, `UpdatesExistingWithoutDuplicate`, `PreservesSoldCountWhenNull`, `WritesPriceHistory`.
- `MarketplaceScrapeConsumerTests` com MassTransit `InMemoryTestHarness` e fakes: `Succeeded`, `FailedAfterThreeBlocks`, `PartialQuota`, `IdempotentOnDuplicate`.
- `ScrapeRunTrackerTests`: `TryStart_OnlyOnce`.

## Definition of Done

- [ ] Projeto `ChinaMarket.Worker.Marketplace` compila, roda em Docker (perfil `workers`) e consome `scrape.marketplace` com `PrefetchCount=1`.
- [ ] Upsert por `(platform_id, external_id)` para listing e seller; `price_history` em toda captura.
- [ ] `ScrapeRunUpdated` chega ao `ScrapeHub` (Redis Pub/Sub + broadcaster no Web).
- [ ] Jobs Hangfire `marketplace-scrape` (12 h) e `marketplace-by-supplier` (diário) registrados e visíveis em `/hangfire`.
- [ ] Seed de `scrape_job` para ML e Shopee nas categorias do grupo 1.
- [ ] Testes listados verdes; `dotnet build -warnaserror` limpo.

## Riscos e observações

- Volume: 2 plataformas × ~10 categorias × 3 queries × 150 itens ≈ 9.000 upserts/12 h — ok para Postgres, mas usar `SaveChangesAsync` por lote de query, não por item.
- Ordem do `price_history` polimórfico exige duas fases de `SaveChanges` — documentar no código.
- Sellers ML novos geram 1 chamada `/users/{id}` cada; limitar com cache em memória por run e pelo rate limiter do 02-01.
- Na Fase 3, `QueryGenerator.SimpleQuery` será substituído por `ITitleNormalizer` do `ChinaMarket.Matching` — manter a interface `ForAsync` estável.

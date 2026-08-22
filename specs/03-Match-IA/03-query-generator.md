# 03 — Gerador de Queries PT-BR e Disparo de Scrape Direcionado

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-04 (RabbitMQ/MassTransit + `ScrapeRequested`), 02-01 (busca ML por query), 02-02 (busca Shopee por query), 03-01 (atributos) |
| Estimativa | 1,5d |
| Status | todo |

## Objetivo

Implementar o **Estágio 2** do funil (§3.2): a partir do `NormalizedTitle` de um produto do fornecedor, gerar 1 query determinística por template (`{tipo_produto} {modelo} {atributo_chave}`) e, opcionalmente, 3 variações em PT-BR por um LLM barato, cacheadas por produto. As queries são publicadas como `ScrapeRequested` direcionado (busca por palavra-chave no ML/Shopee) para que os listings candidatos existam no banco **antes** da recuperação vetorial.

## Contexto

§3.2 Estágio 2: "Template: `{tipo_produto} {modelo} {atributo_chave}` → ex.: `"drone e88 pro câmera dupla"`, `"fone tws bluetooth 5.3"`. Opcional: LLM barato gera 3 variações de busca em português (cacheadas por produto)". Diagrama §3.2: `Geração de queries → Marketplace Scraper busca top-N anúncios → Recuperação vetorial`. §1.1: fila `scrape.marketplace` consumida pelo `Worker.Marketplace`; §5.2: ML preferencialmente via API oficial `/sites/MLB/search?q=`.

## Escopo

**Dentro**
- `IQueryGenerator` + `TemplateQueryGenerator` (sem rede) + `LlmQueryExpander` (opcional, `IChatClient`).
- `SearchQuery` record, dedupe e limite de 4 queries/produto.
- `QueryCache` no Redis (`IDistributedCache`) com TTL 7 dias por `supplier_product_id`.
- `MarketplaceSearchDispatcher`: publica `ScrapeRequested` para ML e Shopee por query, com deduplicação (`search_request` recente).
- Extensão do contrato `ScrapeRequested` (se necessário) com `Query` e `MaxItems`.

**Fora**
- Implementação do scraper de busca (02-01/02-02). Ordenação/relevância dos resultados de busca.
- Disparo do match em si (03-06 é quem chama o dispatcher e depois espera `ScrapeCompleted`).

## Tarefas

### 1. Contratos — `src/ChinaMarket.Core/Messaging/ScrapeRequested.cs` (ajuste, agente dotnet-core-data se já existir)

```csharp
public sealed record ScrapeRequested(
    Guid RequestId,
    PlatformCode Platform,                 // MercadoLivre | Shopee
    ScrapeKind Kind,                       // Category | Search | Product
    string? Query,                         // usado quando Kind == Search
    int MaxItems,                          // top-N a persistir (padrão 30)
    long? CorrelationSupplierProductId,    // para rastrear a origem no ScrapeCompleted
    DateTimeOffset RequestedAt);

public sealed record ScrapeCompleted(Guid RequestId, PlatformCode Platform, int ItemsUpserted, long? CorrelationSupplierProductId);
```

### 2. Record — `src/ChinaMarket.Matching/Queries/SearchQuery.cs`

```csharp
public sealed record SearchQuery(string Text, string Source /* template | llm */, int Priority /* 0 = principal */);
```

### 3. Interface e gerador por template — `Queries/TemplateQueryGenerator.cs`

```csharp
public interface IQueryGenerator
{
    Task<IReadOnlyList<SearchQuery>> GenerateAsync(long supplierProductId, NormalizedTitle norm, CancellationToken ct);
}

public sealed class TemplateQueryGenerator
{
    private static readonly Dictionary<string, string[]> KeyAttrByType = new()
    {
        ["drone"]        = ["camera dupla", "4k", "1080p", "fpv"],
        ["fone"]         = ["tws", "bt5.3", "bt5.1", "anc"],
        ["capinha"]      = [],                       // compat é o atributo chave
        ["pelicula"]     = ["3d", "privacidade"],
        ["powerbank"]    = ["type-c", "pd"],
        ["carregador"]   = ["type-c", "pd", "magsafe"],
        ["cabo"]         = ["type-c", "lightning"],
        ["smartwatch"]   = [],
        ["caixa de som"] = ["bluetooth"],
        ["suporte"]      = ["magsafe", "veicular"],
    };

    public IReadOnlyList<SearchQuery> Generate(NormalizedTitle n)
    {
        var a = n.Attributes;
        var parts = new List<string>();

        if (a.ProductType is not null) parts.Add(a.ProductType);
        else parts.AddRange(n.Tokens.Take(2));                           // sem tipo: 2 primeiros tokens relevantes

        if (a.Compatibility.Count > 0) parts.Add(a.Compatibility[0]);    // capinha/película: "capinha iphone 15 pro max"
        else if (a.Model is not null) parts.Add(a.Model);                // drone/fone: "drone e88 pro"
        else if (a.Brand is not null) parts.Add(a.Brand);

        if (a.CapacityMah is { } mah) parts.Add($"{mah}mah");

        var key = a.ProductType is not null && KeyAttrByType.TryGetValue(a.ProductType, out var keys)
            ? keys.FirstOrDefault(k => a.Tech.Contains(k) || n.Tokens.Contains(k) || n.Text.Contains(k))
            : null;
        if (key is not null) parts.Add(Humanize(key));

        if (a.Quantity is { } q && a.QuantityKind == "baterias") parts.Add($"{q} baterias");

        var main = string.Join(' ', parts.Distinct());
        var list = new List<SearchQuery> { new(main, "template", 0) };

        // variação curta: só tipo + modelo/compat (amplia recall)
        var shortQ = string.Join(' ', parts.Take(2).Distinct());
        if (shortQ != main && shortQ.Split(' ').Length >= 2) list.Add(new(shortQ, "template", 1));
        return list;
    }

    private static string Humanize(string k) => k switch
    {
        "bt5.3" => "bluetooth 5.3", "bt5.1" => "bluetooth 5.1", "type-c" => "tipo c", _ => k
    };
}
```

Exemplos esperados:
| Título fornecedor | Query principal | Query curta |
|---|---|---|
| Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter | `drone e88 pro camera dupla` | `drone e88 pro` |
| TWS F9-5 Wireless Earphones Bluetooth 5.3 LED Display Power Bank 2000mAh | `fone f9 2000mah tws` | `fone f9` |
| Case For iPhone 15 Pro Max Liquid Silicone Soft Cover | `capinha iphone 15 pro max` | — |
| Tempered Glass Screen Protector Samsung Galaxy A54 2pcs | `pelicula galaxy a54` | — |
| Power Bank 20000mAh Fast Charging PD 22.5W | `powerbank 20000mah tipo c` ou `... pd` | `powerbank 20000mah` |

### 4. Expansão por LLM (opcional) — `Queries/LlmQueryExpander.cs`

```csharp
public sealed class QueryGenerationOptions
{
    public const string Section = "Matching:Queries";
    public bool UseLlmExpansion { get; set; } = false;
    public int LlmVariations { get; set; } = 3;
    public int MaxQueriesPerProduct { get; set; } = 4;
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromDays(7);
}

public sealed record QueryVariations(string[] Queries);

public sealed class LlmQueryExpander(IChatClient llm, IOptions<QueryGenerationOptions> opt, ILogger<LlmQueryExpander> log)
{
    private const string System = """
        Você gera termos de busca curtos (2 a 6 palavras) em português do Brasil para encontrar no Mercado Livre
        e na Shopee o MESMO produto descrito. Use o vocabulário que um comprador brasileiro digitaria
        (ex.: "capinha", "película", "fone bluetooth", "carregador portátil"). Não invente modelo nem marca.
        Não repita a query base. Responda somente no JSON do schema.
        """;

    public async Task<IReadOnlyList<SearchQuery>> ExpandAsync(NormalizedTitle norm, string baseQuery, CancellationToken ct)
    {
        var n = opt.Value.LlmVariations;
        var user = $"Título original: {norm.Raw}\nAtributos: {norm.AttributesJson}\nQuery base: {baseQuery}\nGere {n} variações.";
        try
        {
            var resp = await llm.GetResponseAsync<QueryVariations>(
                [new(ChatRole.System, System), new(ChatRole.User, user)],
                new ChatOptions { Temperature = 0.3f, MaxOutputTokens = 120 }, cancellationToken: ct);
            return resp.Result.Queries
                .Select(q => TextCleaner.Basic(q))
                .Where(q => q.Length >= 4 && q != baseQuery)
                .Distinct().Take(n)
                .Select((q, i) => new SearchQuery(q, "llm", 10 + i)).ToList();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Falha na expansão LLM; seguindo só com template");
            return [];
        }
    }
}
```

Modelo: `gpt-4o-mini` ou equivalente barato, registrado com chave `"cheap"` (`AddKeyedSingleton<IChatClient>("cheap", ...)`); o juiz (03-05) usa a chave `"judge"`. Custo: ~250 tokens/produto → US$ 0,00005/produto.

### 5. Gerador composto com cache — `Queries/CachedQueryGenerator.cs`

```csharp
public sealed class CachedQueryGenerator(
    TemplateQueryGenerator template,
    LlmQueryExpander? expander,              // null quando UseLlmExpansion = false
    IDistributedCache cache,
    IOptions<QueryGenerationOptions> opt) : IQueryGenerator
{
    public async Task<IReadOnlyList<SearchQuery>> GenerateAsync(long supplierProductId, NormalizedTitle norm, CancellationToken ct)
    {
        var key = $"match:queries:{supplierProductId}:{Sha256.Short(norm.Raw)}";
        if (await cache.GetStringAsync(key, ct) is { } json)
            return JsonSerializer.Deserialize<List<SearchQuery>>(json)!;

        var list = template.Generate(norm).ToList();
        if (opt.Value.UseLlmExpansion && expander is not null)
            list.AddRange(await expander.ExpandAsync(norm, list[0].Text, ct));

        var result = list.GroupBy(q => q.Text).Select(g => g.First())
            .OrderBy(q => q.Priority).Take(opt.Value.MaxQueriesPerProduct).ToList();

        await cache.SetStringAsync(key, JsonSerializer.Serialize(result),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = opt.Value.CacheTtl }, ct);
        return result;
    }
}
```

`Sha256.Short(s)`: primeiros 16 hex do SHA-256 UTF-8 (utilitário em `ChinaMarket.Matching/Common/Sha256.cs`, reutilizado em 03-05).

### 6. Dispatcher — `Queries/MarketplaceSearchDispatcher.cs`

```csharp
public sealed class MarketplaceSearchDispatcher(
    IPublishEndpoint bus, IDistributedCache cache, IOptions<QueryGenerationOptions> opt,
    ILogger<MarketplaceSearchDispatcher> log)
{
    private static readonly PlatformCode[] Targets = [PlatformCode.MercadoLivre, PlatformCode.Shopee];

    /// Publica uma busca por (plataforma, query) no máximo a cada 24h. Retorna ids das requisições publicadas.
    public async Task<IReadOnlyList<Guid>> DispatchAsync(long supplierProductId, IReadOnlyList<SearchQuery> queries, CancellationToken ct)
    {
        var ids = new List<Guid>();
        foreach (var q in queries)
        foreach (var p in Targets)
        {
            var dedupeKey = $"match:search-sent:{p}:{Sha256.Short(q.Text)}";
            if (await cache.GetAsync(dedupeKey, ct) is not null) continue;

            var msg = new ScrapeRequested(Guid.NewGuid(), p, ScrapeKind.Search, q.Text, MaxItems: 30,
                                          supplierProductId, DateTimeOffset.UtcNow);
            await bus.Publish(msg, x => x.SetPriority(q.Priority == 0 ? (byte)5 : (byte)3), ct);
            await cache.SetAsync(dedupeKey, [1], new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24) }, ct);
            ids.Add(msg.RequestId);
            log.LogDebug("ScrapeRequested {Platform} q=\"{Query}\" sp={Sp}", p, q.Text, supplierProductId);
        }
        return ids;
    }
}
```

Fila: `scrape.marketplace` (já configurada em 00-04); `Worker.Marketplace` deve honrar `Kind == Search` (02-01/02-02) e publicar `ScrapeCompleted` ao terminar.

### 7. DI

```csharp
public static IServiceCollection AddQueryGeneration(this IServiceCollection s, IConfiguration cfg)
{
    s.Configure<QueryGenerationOptions>(cfg.GetSection(QueryGenerationOptions.Section));
    s.AddSingleton<TemplateQueryGenerator>();
    if (cfg.GetValue<bool>("Matching:Queries:UseLlmExpansion"))
        s.AddSingleton(sp => new LlmQueryExpander(sp.GetRequiredKeyedService<IChatClient>("cheap"),
            sp.GetRequiredService<IOptions<QueryGenerationOptions>>(), sp.GetRequiredService<ILogger<LlmQueryExpander>>()));
    s.AddScoped<IQueryGenerator>(sp => new CachedQueryGenerator(sp.GetRequiredService<TemplateQueryGenerator>(),
        sp.GetService<LlmQueryExpander>(), sp.GetRequiredService<IDistributedCache>(), sp.GetRequiredService<IOptions<QueryGenerationOptions>>()));
    s.AddScoped<MarketplaceSearchDispatcher>();
    return s;
}
```

## Critérios de aceite

- **Given** o `NormalizedTitle` do drone E88 **When** `TemplateQueryGenerator.Generate` **Then** a query principal é `"drone e88 pro camera dupla"` e a curta `"drone e88 pro"`.
- **Given** capinha iPhone 15 Pro Max **Then** única query `"capinha iphone 15 pro max"` (sem query curta, pois seria igual).
- **Given** `UseLlmExpansion = true` e `IChatClient` fake retornando `["capa iphone 15 pro max silicone","case iphone 15 pro max","capinha 15 pro max aveludada"]` **When** `GenerateAsync` **Then** resultado tem 4 queries (1 template + 3 llm), todas normalizadas, sem duplicatas.
- **Given** segunda chamada com o mesmo produto **Then** nenhuma chamada ao `IChatClient` (cache hit).
- **Given** 2 queries **When** `DispatchAsync` **Then** 4 `ScrapeRequested` publicados (2 plataformas × 2 queries); nova chamada em < 24h publica 0.
- **Given** LLM indisponível **Then** `GenerateAsync` retorna só as queries de template e registra warning (sem exceção).

## Testes

- `TemplateQueryGeneratorTests` — `[Theory]` com os 20 títulos de 03-01 → query principal esperada (tabela no teste).
- `CachedQueryGeneratorTests` — `MemoryDistributedCache`, `FakeChatClient` (Microsoft.Extensions.AI permite implementar `IChatClient` em ~20 linhas; retornar JSON de `QueryVariations`), verifica cache e fallback.
- `MarketplaceSearchDispatcherTests` — MassTransit `InMemoryTestHarness`: `Published.Select<ScrapeRequested>()` conta 4; dedupe em 24h.
- Todos `[Trait("Category","Matching")]`.

## Definition of Done

- [ ] Build e testes verdes.
- [ ] `ScrapeRequested` com `Kind/Query/MaxItems/CorrelationSupplierProductId` aceito pelo `Worker.Marketplace` (alinhar com playwright-scraper; abrir sub-tarefa em 02-01/02-02 se o campo não existir).
- [ ] `AddQueryGeneration` registrado em Web e no worker de matching (03-06).
- [ ] `appsettings.json` com `Matching:Queries` e `UseLlmExpansion=false` por padrão.
- [ ] Log estruturado de cada `ScrapeRequested` publicado com `supplierProductId`.

## Riscos e observações

- **Excesso de scrapes**: 1 produto → até 8 mensagens; com 5.000 produtos são 40 mil buscas. Mitigação: dedupe 24h por (plataforma, query), queries curtas compartilhadas entre produtos do mesmo modelo, `MaxQueriesPerProduct=4` e rate limit do worker (§5.3).
- **Template sem tipo de produto** (título fora do vocabulário): fallback para 2 primeiros tokens pode gerar query ruim; o LLM opcional resolve a maioria. Métrica `query_without_type_total` para acompanhar.
- **Assincronia**: o match (03-06) não deve esperar indefinidamente pelo scrape; ele roda com o que existir e reprocessa ao receber `ScrapeCompleted` correlacionado.

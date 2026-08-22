# 02 — Embeddings e Busca Vetorial (pgvector)

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-02 (Postgres + pgvector no Compose), 00-03 (entidades com `Vector(1536)` e índice HNSW), 00-05 (Hangfire), 03-01 (normalizador) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Implementar o **Estágio 3** do funil (§3.2): gerar embeddings dos títulos normalizados com `IEmbeddingGenerator<string, Embedding<float>>` (Microsoft.Extensions.AI), preencher `title_embedding` em lote via job Hangfire e expor `VectorSearchService` que retorna os **top-20 anúncios com cosseno ≥ 0.80** usando EF Core + `Pgvector.EntityFrameworkCore`. Sem Repository (ADR #8): serviço com `IDbContextFactory<AppDbContext>`.

## Contexto

§3.2 Estágio 3: "Embeddings com `text-embedding-3-small` (OpenAI/Azure) ou modelo local `bge-m3` via ONNX Runtime em C# (multilíngue, roda sem custo por chamada). Consulta pgvector: `ORDER BY title_embedding <=> @query LIMIT 20 WHERE 1 - (title_embedding <=> @query) >= 0.80`". §2.2: colunas `VECTOR(1536)` e índices `hnsw (title_embedding vector_cosine_ops)` já criados na Fase 0. §1.3: `UseNpgsql(cs, npg => npg.UseVector())`. ADR #3: `Microsoft.Extensions.AI` para trocar provedor sem refatorar. O esqueleto em §3.3 cita `IListingVectorRepository`; **esta spec substitui por `VectorSearchService`** para aderir à ADR #8 (sem Repository).

## Escopo

**Dentro**
- Registro de `IEmbeddingGenerator<string, Embedding<float>>` com OpenAI `text-embedding-3-small` (padrão) e alternativa ONNX `bge-m3` local atrás de `EmbeddingOptions.Provider`.
- `EmbeddingBackfillJob` (Hangfire recorrente) para `supplier_product` e `marketplace_listing` sem vetor, em lotes.
- `VectorSearchService.NearestListingsAsync(...)` com query EF + `CosineDistance`.
- `ListingCandidate` record.
- Testes de integração com Testcontainers `pgvector/pgvector:pg17`.

**Fora**
- Índice HNSW e migrations (Fase 0). Geração de queries de busca (03-03). Cache de veredito (03-05).
- Re-embedding ao trocar de modelo (requer nova coluna/dimensão; registrar como débito).

## Tarefas

### 1. Pacotes — `src/ChinaMarket.Matching/ChinaMarket.Matching.csproj`

```xml
<PackageReference Include="Microsoft.Extensions.AI" Version="9.*" />
<PackageReference Include="Microsoft.Extensions.AI.OpenAI" Version="9.*" />
<PackageReference Include="Pgvector.EntityFrameworkCore" Version="0.2.*" />
<PackageReference Include="Microsoft.ML.OnnxRuntime" Version="1.*" Condition="'$(EnableOnnx)'=='true'" />
<PackageReference Include="Microsoft.ML.Tokenizers" Version="1.*" Condition="'$(EnableOnnx)'=='true'" />
```

`Pgvector.EntityFrameworkCore` já é referência de `ChinaMarket.Core` (00-03).

### 2. Options — `src/ChinaMarket.Matching/Embeddings/EmbeddingOptions.cs`

```csharp
public sealed class EmbeddingOptions
{
    public const string Section = "Matching:Embedding";
    public string Provider { get; set; } = "openai";          // openai | onnx
    public string Model { get; set; } = "text-embedding-3-small";
    public int Dimensions { get; set; } = 1536;               // bge-m3 = 1024 → exige coluna própria; ver riscos
    public string? OnnxModelPath { get; set; }                // /models/bge-m3/model.onnx
    public string? OnnxTokenizerPath { get; set; }            // /models/bge-m3/tokenizer.json
    public int BatchSize { get; set; } = 64;
    public int BackfillMaxPerRun { get; set; } = 2_000;
    public double MinCosine { get; set; } = 0.80;
    public int TopK { get; set; } = 20;
}
```

`appsettings.json`:
```json
"Matching": { "Embedding": { "Provider": "openai", "Model": "text-embedding-3-small", "Dimensions": 1536, "BatchSize": 64, "MinCosine": 0.80, "TopK": 20 } },
"OpenAI": { "ApiKey": "<user-secret>" }
```

### 3. DI — `DependencyInjection.cs`

```csharp
public static IServiceCollection AddEmbeddings(this IServiceCollection s, IConfiguration cfg)
{
    s.Configure<EmbeddingOptions>(cfg.GetSection(EmbeddingOptions.Section));
    var opt = cfg.GetSection(EmbeddingOptions.Section).Get<EmbeddingOptions>() ?? new();

    if (opt.Provider.Equals("onnx", StringComparison.OrdinalIgnoreCase))
    {
        s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
            new OnnxBgeM3EmbeddingGenerator(opt, sp.GetRequiredService<ILogger<OnnxBgeM3EmbeddingGenerator>>()));
    }
    else
    {
        // único ponto que referencia o SDK do provedor (regra do agente)
        s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
            new OpenAI.OpenAIClient(cfg["OpenAI:ApiKey"]!)
                .GetEmbeddingClient(opt.Model)
                .AsIEmbeddingGenerator(opt.Dimensions)
                .AsBuilder()
                .UseLogging(sp.GetRequiredService<ILoggerFactory>())
                .UseOpenTelemetry()
                .Build());
    }
    s.AddScoped<VectorSearchService>();
    s.AddScoped<EmbeddingBackfillJob>();
    return s;
}
```

### 4. Alternativa ONNX — `Embeddings/OnnxBgeM3EmbeddingGenerator.cs`

Compilado apenas com `-p:EnableOnnx=true` (`#if ENABLE_ONNX`). Pooling CLS + normalização L2, como recomenda o bge-m3.

```csharp
#if ENABLE_ONNX
public sealed class OnnxBgeM3EmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly InferenceSession _session;
    private readonly Tokenizer _tok;
    private readonly int _dims;

    public OnnxBgeM3EmbeddingGenerator(EmbeddingOptions o, ILogger log)
    {
        _session = new InferenceSession(o.OnnxModelPath!, new SessionOptions { IntraOpNumThreads = 2 });
        // bge-m3 usa tokenizer XLM-R (SentencePiece); Microsoft.ML.Tokenizers expõe SentencePieceTokenizer
        using var tokStream = File.OpenRead(o.OnnxTokenizerPath!);
        _tok = SentencePieceTokenizer.Create(tokStream, addBeginOfSentence: true, addEndOfSentence: true);
        _dims = o.Dimensions;
        log.LogInformation("bge-m3 ONNX carregado de {Path}", o.OnnxModelPath);
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken ct = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var text in values)
        {
            ct.ThrowIfCancellationRequested();
            var ids = _tok.EncodeToIds(text, maxTokenCount: 128, out _, out _).Select(i => (long)i).ToArray();
            var mask = Enumerable.Repeat(1L, ids.Length).ToArray();
            var shape = new[] { 1, ids.Length };
            using var r = _session.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
                NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
            });
            var hidden = r.First().AsTensor<float>();           // [1, seq, 1024]
            var vec = new float[_dims];
            for (var d = 0; d < _dims; d++) vec[d] = hidden[0, 0, d];   // CLS pooling
            var norm = MathF.Sqrt(vec.Sum(x => x * x));
            for (var d = 0; d < _dims; d++) vec[d] /= norm;
            result.Add(new Embedding<float>(vec));
        }
        return await Task.FromResult(result);
    }

    public object? GetService(Type t, object? key = null) => t.IsInstanceOfType(this) ? this : null;
    public void Dispose() => _session.Dispose();
}
#endif
```

> Como a coluna é `vector(1536)`, usar bge-m3 (1024 dims) exige `Dimensions=1024` **e** uma migration alterando a coluna. Decisão desta fase: OpenAI em produção, ONNX como opção de dev offline/contingência. Documentar no `README` do projeto Matching.

### 5. Record de candidato — `Vector/ListingCandidate.cs`

```csharp
public sealed record ListingCandidate(
    long Id, short PlatformId, string TitleRaw, string TitleNormalized, string AttributesJson,
    decimal CurrentPriceBrl, int? SoldCount, string? ImageUrl, string Url, double Similarity);
```

### 6. Serviço de busca — `Vector/VectorSearchService.cs`

```csharp
using Pgvector;
using Pgvector.EntityFrameworkCore;

public sealed class VectorSearchService(
    IDbContextFactory<AppDbContext> factory,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IOptions<EmbeddingOptions> options)
{
    private readonly EmbeddingOptions _o = options.Value;

    public async Task<Vector> EmbedAsync(string normalizedText, CancellationToken ct)
    {
        var emb = await embedder.GenerateEmbeddingVectorAsync(normalizedText, cancellationToken: ct);
        return new Vector(emb);
    }

    /// Top-K anúncios por cosseno ≥ minCos. Usa o índice HNSW (ORDER BY distância + LIMIT).
    public async Task<IReadOnlyList<ListingCandidate>> NearestListingsAsync(
        Vector query, int? topK = null, double? minCos = null, short? platformId = null, CancellationToken ct = default)
    {
        var k = topK ?? _o.TopK;
        var maxDistance = 1.0 - (minCos ?? _o.MinCosine);   // cos ≥ 0.80  ⇔  distância ≤ 0.20

        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.MarketplaceListings.AsNoTracking().Where(l => l.TitleEmbedding != null);
        if (platformId is not null) q = q.Where(l => l.PlatformId == platformId);

        // IMPORTANTE: OrderBy pela distância + Take(k) é o que permite o planner usar o HNSW.
        // O filtro de distância é aplicado na mesma expressão (pgvector ≥ 0.5 faz "iterative scan" quando necessário).
        return await q
            .Select(l => new
            {
                l.Id, l.PlatformId, l.TitleRaw, l.TitleNormalized, l.Attributes, l.CurrentPriceBrl,
                l.SoldCount, l.ImageUrl, l.Url,
                Distance = l.TitleEmbedding!.CosineDistance(query)
            })
            .Where(x => x.Distance <= maxDistance)
            .OrderBy(x => x.Distance)
            .Take(k)
            .Select(x => new ListingCandidate(x.Id, x.PlatformId, x.TitleRaw, x.TitleNormalized,
                x.Attributes, x.CurrentPriceBrl, x.SoldCount, x.ImageUrl, x.Url, 1.0 - x.Distance))
            .ToListAsync(ct);
    }

    /// Conveniência para o pipeline: usa o vetor já persistido do supplier_product.
    public async Task<IReadOnlyList<ListingCandidate>> NearestForSupplierProductAsync(long supplierProductId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var vec = await db.SupplierProducts.AsNoTracking()
            .Where(p => p.Id == supplierProductId).Select(p => p.TitleEmbedding).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException($"supplier_product {supplierProductId} sem embedding; rode o backfill.");
        return await NearestListingsAsync(vec, ct: ct);
    }
}
```

SQL gerado esperado (validar com `ToQueryString()` em teste):
```sql
SELECT m.id, ..., m.title_embedding <=> @__query_0 AS "Distance"
FROM marketplace_listing AS m
WHERE m.title_embedding IS NOT NULL AND (m.title_embedding <=> @__query_0) <= @__maxDistance_1
ORDER BY m.title_embedding <=> @__query_0
LIMIT @__k_2
```

Sessão: `SET hnsw.ef_search = 64` via `db.Database.ExecuteSqlRawAsync` antes da consulta quando `k > 20` (não necessário no padrão).

### 7. Backfill — `Embeddings/EmbeddingBackfillJob.cs`

```csharp
public sealed class EmbeddingBackfillJob(
    IDbContextFactory<AppDbContext> factory,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    ITitleNormalizer normalizer,
    IOptions<EmbeddingOptions> options,
    ILogger<EmbeddingBackfillJob> log)
{
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task RunAsync(CancellationToken ct)
    {
        var o = options.Value;
        var done = 0;
        done += await BackfillAsync<SupplierProduct>(o, ct);
        done += await BackfillAsync<MarketplaceListing>(o, ct);
        log.LogInformation("Backfill de embeddings: {Count} registros", done);
    }

    private async Task<int> BackfillAsync<T>(EmbeddingOptions o, CancellationToken ct) where T : class, IHasTitleEmbedding
    {
        var total = 0;
        while (total < o.BackfillMaxPerRun && !ct.IsCancellationRequested)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var batch = await db.Set<T>()
                .Where(e => e.TitleEmbedding == null)
                .OrderBy(e => e.Id).Take(o.BatchSize).ToListAsync(ct);
            if (batch.Count == 0) break;

            var norms = batch.Select(e => normalizer.Normalize(e.TitleRaw)).ToList();
            var texts = norms.Select(n => n.Text.Length == 0 ? e_fallback(n.Raw) : n.Text).ToList();
            var embs = await embedder.GenerateAsync(texts, cancellationToken: ct);

            for (var i = 0; i < batch.Count; i++)
            {
                batch[i].TitleEmbedding = new Vector(embs[i].Vector);
                batch[i].TitleNormalized = texts[i];
                batch[i].Attributes = norms[i].AttributesJson;
            }
            await db.SaveChangesAsync(ct);
            total += batch.Count;
            EmbeddingMetrics.Generated.Add(batch.Count, new("entity", typeof(T).Name));
        }
        return total;

        static string e_fallback(string raw) => raw.Length > 200 ? raw[..200] : raw;
    }
}
```

`IHasTitleEmbedding` (interface em `ChinaMarket.Core/Entities`, adicionar nesta spec via `dotnet-core-data` se não existir): `long Id`, `string TitleRaw`, `string TitleNormalized`, `string Attributes`, `Vector? TitleEmbedding`.

Agendamento em `ChinaMarket.Web/Program.cs`:
```csharp
RecurringJob.AddOrUpdate<EmbeddingBackfillJob>("embedding-backfill", j => j.RunAsync(CancellationToken.None), "*/10 * * * *");
```

Além do recorrente, o consumer de `SupplierProductUpserted`/`ListingUpserted` (se existente em 01-xx/02-xx) pode enfileirar `BackgroundJob.Enqueue` — opcional.

### 8. Métricas — `EmbeddingMetrics.cs`

`Meter("ChinaMarket.Matching")`: `embeddings_generated_total` (counter, tag entity), `embedding_batch_duration_ms` (histogram), `vector_search_candidates` (histogram).

## Critérios de aceite

- **Given** 500 `marketplace_listing` sem vetor **When** `EmbeddingBackfillJob.RunAsync` **Then** todos recebem `title_embedding` não nulo com 1536 dims, `attributes` preenchido, em ≤ 8 chamadas ao provedor (lotes de 64).
- **Given** listing "drone e88 pro camera dupla 4k 2 baterias" embedado e query do fornecedor "drone e88 pro 4k hd camera dupla wifi fpv dobravel" **When** `NearestListingsAsync` **Then** o listing está no resultado com `Similarity ≥ 0.80`.
- **Given** listing "capinha iphone 15 pro max silicone" e a mesma query de drone **Then** o listing não aparece (cos < 0.80).
- **Given** 1.000 listings **When** `NearestListingsAsync(topK: 20)` **Then** retorna ≤ 20, ordenado por `Similarity` decrescente, e `EXPLAIN` mostra `Index Scan using ix_listing_embedding`.
- **Given** `Provider = "onnx"` sem `OnnxModelPath` **When** startup **Then** falha rápido com mensagem clara (`OptionsValidationException`).
- Trocar `Provider` não exige alteração fora de `DependencyInjection.cs`.

## Testes

- `tests/ChinaMarket.UnitTests/Matching/VectorSearchServiceTests.cs` — `[Trait("Category","Matching")]`, `[Collection("pgvector")]` usando `Testcontainers.PostgreSql` com imagem `pgvector/pgvector:pg17`; aplica `db.Database.MigrateAsync()`; `IEmbeddingGenerator` **fake determinístico** (`FakeEmbeddingGenerator`: hash de tokens → vetor 1536 esparso normalizado, de modo que títulos com tokens em comum tenham cosseno alto).
  - `Nearest_ReturnsOnlyAboveThreshold`, `Nearest_RespectsTopK`, `Nearest_FiltersByPlatform`, `Nearest_UsesHnswIndex` (via `EXPLAIN` em `ExecuteSqlRaw`).
- `EmbeddingBackfillJobTests` — lote, idempotência (segunda execução não chama o gerador), fallback para texto vazio.
- `OpenAiEmbeddingLiveTests` — `[Trait("Category","Live")]`, só roda com `OPENAI_API_KEY`; valida dimensão 1536 e cosseno entre os dois títulos de drone E88 ≥ 0.80.
- `DependencyInjectionTests` — resolve `IEmbeddingGenerator` para ambos os providers (ONNX com `Skip` se modelo ausente).

## Definition of Done

- [ ] `dotnet build src/ChinaMarket.Matching` limpo; build com `-p:EnableOnnx=true` também compila.
- [ ] Testes `Category=Matching` verdes com Testcontainers; `Category=Live` documentado.
- [ ] `embedding-backfill` visível no Hangfire dashboard e executando a cada 10 min.
- [ ] `ToQueryString()` do `NearestListingsAsync` registrado no teste e usa `<=>`.
- [ ] Métricas exportadas via OpenTelemetry (visíveis no Seq/Grafana).
- [ ] Custo documentado: text-embedding-3-small ≈ US$ 0,02 / 1M tokens → 100 mil títulos (~25 tokens) ≈ US$ 0,05.

## Riscos e observações

- **Dimensão fixa 1536**: mudar de modelo invalida todos os vetores; manter `embedding_model` em `appsettings` e, se trocar, zerar coluna via migration + backfill completo (≈ minutos para 100 mil registros).
- **HNSW + filtro WHERE**: com filtro de distância e `platform_id`, o planner pode cair em seq scan; testar com `EXPLAIN ANALYZE` e, se necessário, criar índice parcial por plataforma (Fase 6).
- **Rate limit OpenAI**: usar `UseRateLimiting`/Polly no pipeline `AsBuilder()` se o backfill inicial for grande; `BatchSize = 64` e `BackfillMaxPerRun = 2000` mantêm ~30 req/10 min.
- **Textos vazios** após normalização (só stopwords/emoji): fallback para `title_raw` truncado, nunca string vazia (a API rejeita).

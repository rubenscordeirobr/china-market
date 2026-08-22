# 05 — LLM Juiz com Structured Output (IChatClient)

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-02 (Redis), 03-01 (atributos), 03-02 (ListingCandidate), 03-04 (RuleResult) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Implementar o **Estágio 5** do funil (§3.2): `IMatchJudge` que, dado um par (produto do fornecedor, anúncio candidato), consulta um LLM via `IChatClient.GetResponseAsync<MatchVerdict>` (structured output / JSON Schema), com prompt versionado em arquivo, few-shots reais, suporte opcional a imagem, cache Redis por hash SHA-256 (TTL 30 dias) e thresholds em `MatchingOptions`.

## Contexto

§3.2 Estágio 5: "Prompt com structured output (JSON Schema) usando `Microsoft.Extensions.AI` (`IChatClient`) — troca OpenAI ↔ Azure OpenAI ↔ Anthropic ↔ Ollama sem alterar código. Entrada: título + atributos + imagem principal (multimodal opcional). Saída: `{ is_same_product, confidence, differences, rationale }`. Few-shot com 8–10 exemplos reais de cada grupo; cache por hash no Redis por 30 dias." §3.3: `MatchVerdict(bool IsSameProduct, double Confidence, string[] Differences, string Rationale)`; confiança ≥ 0.90 → `auto`, 0.70–0.89 → `review`, < 0.70 → rejeitado. Regras do agente: prompt em `Prompts/judge.pt-BR.txt`, exemplos em `Prompts/examples/*.json`, thresholds em `MatchingOptions`.

## Escopo

**Dentro**
- `MatchVerdict`, `MatchingOptions`, `IMatchJudge`, `LlmMatchJudge`.
- `Prompts/judge.pt-BR.txt` + `Prompts/examples/*.json` (6 exemplos: 3 Acessórios Mobile, 3 Eletrônicos em Alta).
- `PromptLoader` (embedded resources, carregado uma vez).
- Cache Redis via `IDistributedCache` com chave `match:verdict:{sha256}`.
- Modo multimodal por flag (`IncludeImages`), com download/redimensionamento não incluso (envia URL pública como `UriContent`).
- Estimativa de custo e métricas de tokens.

**Fora**
- Orquestração (03-06), revisão humana (03-07), cache de queries (03-03).

## Tarefas

### 1. Options — `src/ChinaMarket.Matching/MatchingOptions.cs`

```csharp
public sealed class MatchingOptions
{
    public const string Section = "Matching";
    public double AutoThreshold { get; set; } = 0.90;
    public double ReviewThreshold { get; set; } = 0.70;
    public string JudgeModel { get; set; } = "gpt-4o-mini";
    public bool IncludeImages { get; set; } = false;
    public int VerdictCacheDays { get; set; } = 30;
    public int MaxLlmPairsPerProduct { get; set; } = 8;   // guarda de custo por produto
    public string PromptVersion { get; set; } = "v1";      // entra no hash do cache
}
```

Validação no startup: `0 < ReviewThreshold < AutoThreshold ≤ 1` (`ValidateOnStart`).

### 2. Veredito — `Judge/MatchVerdict.cs`

```csharp
[Description("Decisão se dois anúncios correspondem ao mesmo produto físico")]
public sealed record MatchVerdict(
    [property: Description("true somente se for o mesmo produto, mesma variante/compatibilidade e mesmo conteúdo de kit")]
    bool IsSameProduct,
    [property: Description("confiança de 0.0 a 1.0 na resposta is_same_product")]
    double Confidence,
    [property: Description("diferenças objetivas encontradas; vazio se nenhuma")]
    string[] Differences,
    [property: Description("justificativa curta em português, máximo 2 frases")]
    string Rationale);
```

`Microsoft.Extensions.AI` gera o JSON Schema a partir do record e das `[Description]` (usa `System.Text.Json` naming: configurar `JsonNamingPolicy.SnakeCaseLower` no `AIJsonUtilities` options para casar com o prompt).

### 3. Prompt — `src/ChinaMarket.Matching/Prompts/judge.pt-BR.txt` (Embedded Resource)

```
Você é um especialista em catálogo de e-commerce brasileiro (Mercado Livre, Shopee) e em importação de
eletrônicos e acessórios de celular da China (AliExpress, Rakumart).

TAREFA
Decida se o Produto A (anúncio do fornecedor chinês) e o Produto B (anúncio no marketplace brasileiro)
são o MESMO produto físico que um comprador receberia.

CRITÉRIOS — responda is_same_product = true somente se TODOS forem verdadeiros:
1. Mesmo tipo de produto (capinha ≠ película; fone ≠ caixa de som).
2. Mesmo modelo/variante quando houver (E88 Pro ≠ E88; LP40 Pro ≠ LP40; F9 ≈ F9-5 somente se a
   descrição indicar a mesma geração).
3. Mesma compatibilidade exata (iPhone 15 Pro Max ≠ iPhone 15 Pro; Galaxy A54 ≠ A34).
4. Mesma capacidade/especificação crítica (10000 mAh ≠ 20000 mAh; 4K vs 1080p em drones conta como diferença).
5. Mesmo conteúdo de kit (1 unidade ≠ kit 3; drone com 2 baterias ≠ drone com 1 bateria — considere
   diferença, mas se B não informa baterias e A informa, trate como provável mesmo produto com confiança menor).
6. Marca: produtos genéricos/sem marca são equivalentes entre si; marca declarada diferente = produtos diferentes.

IGNORE: palavras de marketing ("original", "premium", "frete grátis", "promoção"), ano, cor quando o anúncio
oferece várias cores, idioma (inglês/chinês/português), ordem das palavras e diferenças de quantidade de
anúncio (ex.: "10 pcs" no atacado do fornecedor NÃO é kit para o consumidor; considere a unidade).

CALIBRAÇÃO DE CONFIANÇA
- 0.95–1.00: modelo + compatibilidade/capacidade + kit batem explicitamente nos dois títulos.
- 0.80–0.94: tudo bate, mas um lado omite um atributo secundário (ex.: versão Bluetooth, nº de baterias).
- 0.50–0.79: mesmo tipo e modelo provável, mas há ambiguidade real (modelo só de um lado, kit não informado).
- 0.00–0.49: algum critério 1–6 falha objetivamente.

Use os exemplos a seguir como referência de formato e rigor.

{{EXAMPLES}}

Responda apenas com o JSON do schema fornecido. Escreva rationale em português, no máximo 2 frases.
```

### 4. Few-shots — `Prompts/examples/*.json`

Formato: `{ "group": "...", "a": { "title": "...", "attributes": {...} }, "b": { "title": "...", "attributes": {...} }, "verdict": MatchVerdict }`. O `PromptLoader` renderiza cada um como bloco "Exemplo N / Produto A / Produto B / Resposta".

`01-drone-e88-same.json` (hot_electronics)
```json
{ "group": "hot_electronics",
  "a": { "title": "Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift",
         "attributes": { "product_type": "drone", "model": "e88 pro", "tech": ["4k","fpv","hd","wifi"] } },
  "b": { "title": "Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável",
         "attributes": { "product_type": "drone", "model": "e88 pro", "quantity": 2, "quantity_kind": "baterias", "tech": ["4k"] } },
  "verdict": { "is_same_product": true, "confidence": 0.88,
               "differences": ["B informa 2 baterias; A não informa quantidade de baterias"],
               "rationale": "Mesmo modelo E88 Pro com câmera dupla 4K e dobrável. A quantidade de baterias do kit não é confirmada em A." } }
```

`02-drone-e88-vs-e99-diff.json` (hot_electronics)
```json
{ "group": "hot_electronics",
  "a": { "title": "Mini Drone E99 Pro2 Wifi Fpv Dual Camera HD Foldable 3 Batteries",
         "attributes": { "product_type": "drone", "model": "e99 pro", "quantity": 3, "quantity_kind": "baterias" } },
  "b": { "title": "Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável",
         "attributes": { "product_type": "drone", "model": "e88 pro", "quantity": 2, "quantity_kind": "baterias" } },
  "verdict": { "is_same_product": false, "confidence": 0.97,
               "differences": ["modelo E99 Pro2 vs E88 Pro", "3 baterias vs 2 baterias"],
               "rationale": "Modelos diferentes (E99 Pro2 e E88 Pro) e kits com número de baterias distinto." } }
```

`03-fone-lp40pro-same.json` (hot_electronics)
```json
{ "group": "hot_electronics",
  "a": { "title": "Lenovo LP40 Pro TWS Earbuds Bluetooth 5.1 Noise Reduction Wireless Headphones",
         "attributes": { "product_type": "fone", "brand": "lenovo", "model": "lp40 pro", "tech": ["bt5.1","tws"] } },
  "b": { "title": "Fone Bluetooth Lenovo LP40 Pro TWS Preto Original",
         "attributes": { "product_type": "fone", "brand": "lenovo", "model": "lp40 pro", "tech": ["tws"], "color": "preto" } },
  "verdict": { "is_same_product": true, "confidence": 0.97, "differences": [],
               "rationale": "Mesma marca e modelo LP40 Pro TWS; cor e 'original' são detalhes de anúncio." } }
```

`04-capinha-15promax-same.json` (mobile_acc)
```json
{ "group": "mobile_acc",
  "a": { "title": "Case For iPhone 15 Pro Max Liquid Silicone Soft Cover Shockproof Phone Case",
         "attributes": { "product_type": "capinha", "compatibility": ["iphone 15 pro max"] } },
  "b": { "title": "Capinha Silicone Aveludada iPhone 15 Pro Max Frete Grátis",
         "attributes": { "product_type": "capinha", "compatibility": ["iphone 15 pro max"] } },
  "verdict": { "is_same_product": true, "confidence": 0.93, "differences": [],
               "rationale": "Capa de silicone líquido para o mesmo aparelho; 'aveludada' descreve o forro interno típico desse tipo." } }
```

`05-capinha-15pro-vs-15promax-diff.json` (mobile_acc)
```json
{ "group": "mobile_acc",
  "a": { "title": "Liquid Silicone Case For iPhone 15 Pro Magnetic Wireless Charging Cover",
         "attributes": { "product_type": "capinha", "compatibility": ["iphone 15 pro"], "tech": ["magsafe"] } },
  "b": { "title": "Capinha Silicone Aveludada iPhone 15 Pro Max Frete Grátis",
         "attributes": { "product_type": "capinha", "compatibility": ["iphone 15 pro max"] } },
  "verdict": { "is_same_product": false, "confidence": 0.98,
               "differences": ["iPhone 15 Pro vs iPhone 15 Pro Max (tamanhos diferentes)", "A é magnética, B não informa"],
               "rationale": "Compatibilidade distinta: a capa do 15 Pro não serve no 15 Pro Max." } }
```

`06-pelicula-kit3-vs-unidade-diff.json` (mobile_acc)
```json
{ "group": "mobile_acc",
  "a": { "title": "Tempered Glass Screen Protector For Samsung Galaxy A54 9H Full Cover",
         "attributes": { "product_type": "pelicula", "compatibility": ["galaxy a54"] } },
  "b": { "title": "Kit 3 Película 3D Vidro Galaxy A54 5G",
         "attributes": { "product_type": "pelicula", "compatibility": ["galaxy a54"], "quantity": 3, "quantity_kind": "kit" } },
  "verdict": { "is_same_product": false, "confidence": 0.90,
               "differences": ["B é kit com 3 unidades; A é unidade"],
               "rationale": "Mesma película para o Galaxy A54, mas B vende kit de 3, o que altera custo e comparação de preço." } }
```

### 5. Loader — `Judge/PromptLoader.cs`

```csharp
public sealed class PromptLoader
{
    public string SystemPrompt { get; }

    public PromptLoader()
    {
        var asm = typeof(PromptLoader).Assembly;
        string Read(string res) { using var s = asm.GetManifestResourceStream(res)!; using var r = new StreamReader(s); return r.ReadToEnd(); }
        var template = Read("ChinaMarket.Matching.Prompts.judge.pt-BR.txt");
        var examples = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("ChinaMarket.Matching.Prompts.examples.") && n.EndsWith(".json"))
            .OrderBy(n => n)
            .Select((n, i) => RenderExample(i + 1, JsonDocument.Parse(Read(n)).RootElement));
        SystemPrompt = template.Replace("{{EXAMPLES}}", string.Join("\n\n", examples));
    }

    private static string RenderExample(int i, JsonElement e) => $"""
        Exemplo {i}
        Produto A: {e.GetProperty("a").GetProperty("title").GetString()} | atributos: {e.GetProperty("a").GetProperty("attributes").GetRawText()}
        Produto B: {e.GetProperty("b").GetProperty("title").GetString()} | atributos: {e.GetProperty("b").GetProperty("attributes").GetRawText()}
        Resposta: {e.GetProperty("verdict").GetRawText()}
        """;
}
```

### 6. Juiz — `Judge/LlmMatchJudge.cs`

```csharp
public interface IMatchJudge
{
    Task<JudgeOutcome> JudgeAsync(JudgeInput input, CancellationToken ct);
}

public sealed record JudgeInput(
    string SupplierTitle, string SupplierAttributesJson, string? SupplierImageUrl,
    string ListingTitle, string ListingAttributesJson, string? ListingImageUrl,
    decimal LandedCostBrl, decimal ListingPriceBrl);

public sealed record JudgeOutcome(MatchVerdict Verdict, bool FromCache, int InputTokens, int OutputTokens);

public sealed class LlmMatchJudge(
    [FromKeyedServices("judge")] IChatClient llm,
    IDistributedCache cache,
    PromptLoader prompts,
    IOptions<MatchingOptions> options,
    ILogger<LlmMatchJudge> log) : IMatchJudge
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<JudgeOutcome> JudgeAsync(JudgeInput i, CancellationToken ct)
    {
        var o = options.Value;
        var key = $"match:verdict:{o.PromptVersion}:{Sha256.Hex($"{i.SupplierTitle}|{i.ListingTitle}")}";

        if (await cache.GetStringAsync(key, ct) is { } hit)
        {
            JudgeMetrics.CacheHits.Add(1);
            return new(JsonSerializer.Deserialize<MatchVerdict>(hit, Json)!, true, 0, 0);
        }

        var user = new ChatMessage(ChatRole.User, BuildUserContent(i, o.IncludeImages));
        var messages = new List<ChatMessage> { new(ChatRole.System, prompts.SystemPrompt), user };
        var chatOptions = new ChatOptions { Temperature = 0f, MaxOutputTokens = 200, ModelId = o.JudgeModel };

        var sw = Stopwatch.StartNew();
        var resp = await llm.GetResponseAsync<MatchVerdict>(messages, Json, chatOptions, useJsonSchemaResponseFormat: true, cancellationToken: ct);
        sw.Stop();

        if (!resp.TryGetResult(out var verdict) || verdict is null)
        {
            log.LogWarning("LLM não retornou JSON válido para par; tratando como inconclusivo. Raw: {Raw}", resp.Text);
            verdict = new MatchVerdict(false, 0.0, ["resposta inválida do modelo"], "Inconclusivo: resposta fora do schema.");
        }
        verdict = verdict with { Confidence = Math.Clamp(verdict.Confidence, 0, 1) };

        var inTok = (int)(resp.Usage?.InputTokenCount ?? 0); var outTok = (int)(resp.Usage?.OutputTokenCount ?? 0);
        JudgeMetrics.Record(inTok, outTok, sw.Elapsed.TotalMilliseconds, verdict.Confidence);

        await cache.SetStringAsync(key, JsonSerializer.Serialize(verdict, Json),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(o.VerdictCacheDays) }, ct);
        return new(verdict, false, inTok, outTok);
    }

    private static IList<AIContent> BuildUserContent(JudgeInput i, bool images)
    {
        var text = $"""
            Produto A (fornecedor): {i.SupplierTitle}
            Atributos A: {i.SupplierAttributesJson}
            Custo landed estimado A: R$ {i.LandedCostBrl:F2}

            Produto B (marketplace): {i.ListingTitle}
            Atributos B: {i.ListingAttributesJson}
            Preço B: R$ {i.ListingPriceBrl:F2}
            """;
        var list = new List<AIContent> { new TextContent(text) };
        if (images)
        {
            if (Uri.TryCreate(i.SupplierImageUrl, UriKind.Absolute, out var ua)) list.Add(new UriContent(ua, "image/jpeg"));
            if (Uri.TryCreate(i.ListingImageUrl, UriKind.Absolute, out var ub)) list.Add(new UriContent(ub, "image/jpeg"));
        }
        return list;
    }
}
```

### 7. DI — `DependencyInjection.cs`

```csharp
public static IServiceCollection AddMatchJudge(this IServiceCollection s, IConfiguration cfg)
{
    s.AddOptions<MatchingOptions>().Bind(cfg.GetSection(MatchingOptions.Section))
        .Validate(o => o.ReviewThreshold > 0 && o.ReviewThreshold < o.AutoThreshold && o.AutoThreshold <= 1, "Thresholds inválidos")
        .ValidateOnStart();
    s.AddSingleton<PromptLoader>();
    // único ponto com SDK de provedor
    s.AddKeyedSingleton<IChatClient>("judge", (sp, _) =>
        new OpenAI.OpenAIClient(cfg["OpenAI:ApiKey"]!).GetChatClient(cfg["Matching:JudgeModel"] ?? "gpt-4o-mini")
            .AsIChatClient().AsBuilder()
            .UseLogging(sp.GetRequiredService<ILoggerFactory>())
            .UseOpenTelemetry()
            .Build());
    s.AddKeyedSingleton<IChatClient>("cheap", (sp, _) => sp.GetRequiredKeyedService<IChatClient>("judge"));
    s.AddScoped<IMatchJudge, LlmMatchJudge>();
    return s;
}
```

Para Ollama local: trocar o factory por `new OllamaChatClient(new Uri("http://localhost:11434"), "qwen2.5:7b")` — nenhuma outra linha muda.

### 8. Custo estimado por 1.000 pares

| Item | Tokens/par | 1.000 pares |
|---|---|---|
| System prompt + 6 few-shots | ≈ 1.400 (cacheável pelo provedor: −50%) | 1,4 M in |
| Conteúdo do par (texto) | ≈ 180 | 0,18 M in |
| Saída | ≈ 80 | 0,08 M out |
| **gpt-4o-mini** (US$ 0,15/M in, 0,60/M out) | | **≈ US$ 0,29** (≈ US$ 0,18 com prompt caching) |
| + 2 imagens (low detail ≈ 85 tok cada) | +170 | + US$ 0,03 |
| Cache Redis hit-rate esperado após 1ª semana | | 40–60% → custo efetivo ≈ US$ 0,12–0,17 |

Com o funil (§9: ~5% dos pares chegam ao LLM), 100 mil pares candidatos/mês ≈ 5.000 chamadas ≈ **US$ 1,50/mês**.

## Critérios de aceite

- **Given** `IChatClient` fake que responde `{"is_same_product":true,"confidence":0.93,"differences":[],"rationale":"..."}` **When** `JudgeAsync` **Then** `Verdict.Confidence == 0.93`, `FromCache == false`, e a chave `match:verdict:v1:<sha>` existe no cache com TTL ≈ 30d.
- **Given** segunda chamada com os mesmos títulos **Then** `FromCache == true` e o fake **não** é invocado.
- **Given** títulos iguais mas `PromptVersion` alterado **Then** cache miss (nova chave).
- **Given** fake que retorna texto não-JSON **Then** veredito inconclusivo `(false, 0.0)`, sem exceção, warning logado.
- **Given** fake retornando `confidence: 1.7` **Then** clamp para 1.0.
- **Given** `IncludeImages = true` e URLs válidas **Then** a mensagem de usuário contém 1 `TextContent` + 2 `UriContent`.
- **Given** `AutoThreshold = 0.6, ReviewThreshold = 0.7` **When** startup **Then** `OptionsValidationException`.
- O system prompt renderizado contém "Exemplo 6" e nenhum `{{EXAMPLES}}` residual.

## Testes

- `tests/ChinaMarket.UnitTests/Matching/LlmMatchJudgeTests.cs` — `FakeChatClient : IChatClient` configurável (fila de respostas, contador de chamadas, captura das mensagens); `MemoryDistributedCache`; todos os critérios acima.
- `PromptLoaderTests` — carrega 6 exemplos, ordem estável, JSON de cada exemplo desserializa em `MatchVerdict`.
- `MatchingOptionsValidationTests`.
- `LlmMatchJudgeLiveTests` — `[Trait("Category","Live")]`, roda os 6 exemplos contra o modelo real e exige que `is_same_product` coincida em ≥ 5/6 e que os casos "same" tenham `confidence ≥ 0.80` (detecção de regressão de prompt).

## Definition of Done

- [ ] Build limpo; `Prompts/**` como `EmbeddedResource`.
- [ ] Testes `Category=Matching` verdes; `Category=Live` verde pelo menos uma vez com `OPENAI_API_KEY` (evidência no PR).
- [ ] Nenhum `using OpenAI` fora de `DependencyInjection.cs`.
- [ ] Métricas `llm_judge_calls_total`, `llm_judge_cache_hits_total`, `llm_judge_tokens_total{direction}`, `llm_judge_latency_ms`, histogram `llm_judge_confidence`.
- [ ] Tabela de custo acima conferida com os preços vigentes e registrada no `README` do projeto Matching.

## Riscos e observações

- **Drift do modelo**: atualização silenciosa do provedor muda a calibração. `PromptVersion` + teste Live com 6 exemplos + histogram de confiança detectam; rótulos humanos (03-07/03-08) recalibram thresholds.
- **Imagens**: multimodal eleva muito a precisão em capinhas/películas mas dobra latência e expõe URLs de terceiros ao provedor; manter desligado por padrão e ligar só para `product_type in (capinha, pelicula)` em iteração futura.
- **Structured output não suportado** por alguns modelos (Ollama antigos): `useJsonSchemaResponseFormat: false` faz o M.E.AI injetar o schema no prompt; o fallback "inconclusivo" protege o pipeline.
- **Cache por título** ignora mudança de atributos/preço; aceitável porque título é a identidade do par e o filtro determinístico (03-04) roda antes e sem cache.

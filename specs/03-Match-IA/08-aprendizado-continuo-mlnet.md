# 08 — Aprendizado Contínuo com ML.NET (classificador leve substitui o LLM nos casos fáceis)

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-05 (Hangfire), 03-04 (RuleResult.MatchedAttributes), 03-05 (IMatchJudge), 03-06 (pipeline), 03-07 (match_label) |
| Estimativa | 2,5d |
| Status | todo |

## Objetivo

Implementar o **Estágio 6** do funil (§3.2): exportar `match_label`, treinar semanalmente um classificador binário ML.NET com features baratas (cosseno, nº de atributos coincidentes, razão de preço, Jaccard de tokens), avaliar em holdout e, **somente** se a precisão nas faixas de alta confiança for ≥ 0,97, ativar o modelo como "juiz rápido" que decide os pares fáceis sem chamar o LLM. O LLM continua sendo o juiz para tudo que o modelo não decide com segurança.

## Contexto

§3.2 Estágio 6: "Cada confirmação/rejeição humana no dashboard vira exemplo rotulado. Semanalmente: recalcula thresholds e, com > 2.000 rótulos, treina um classificador leve com ML.NET (features: cosseno, nº de atributos coincidentes, razão de preço, diff de tokens) que substitui o LLM nos casos fáceis." §9: "Custo de LLM → funil, cache 30 dias, migração para ML.NET". Regra do agente: thresholds em options, nunca constantes; testes sem rede.

## Escopo

**Dentro**
- `MatchLabelExporter` (consulta `match_label` → `IDataView`), `MatchFeatures`/`MatchPrediction`.
- `MatchModelTrainer` (ML.NET `FastTree`/`LightGbm` binário), avaliação em holdout estratificado, métricas por faixa de score.
- `ModelGate` com critério de promoção; persistência do modelo (`models/match-clf-{version}.zip`) + registro em tabela `match_model`.
- `FastPathMatchJudge : IMatchJudge` (decorator) que usa `PredictionEnginePool` e delega ao LLM quando fora das faixas seguras.
- `MatchModelTrainingJob` (Hangfire semanal) + recálculo de thresholds sugeridos (relatório, sem auto-aplicar).
- Testes com dataset sintético determinístico.

**Fora**
- Features de texto densas (embeddings como input do classificador) — iteração 2. Active learning / seleção de pares para rotular. AutoML.

## Tarefas

### 1. Pacotes — `ChinaMarket.Matching.csproj`

```xml
<PackageReference Include="Microsoft.ML" Version="4.*" />
<PackageReference Include="Microsoft.ML.FastTree" Version="4.*" />
<PackageReference Include="Microsoft.Extensions.ML" Version="4.*" />
```

### 2. Tabela de modelos — `match_model` (dotnet-core-data)

```sql
CREATE TABLE match_model (
    id             SERIAL PRIMARY KEY,
    version        VARCHAR(40) UNIQUE NOT NULL,       -- 2026-08-24T03-00
    path           TEXT NOT NULL,
    train_rows     INT NOT NULL,
    holdout_rows   INT NOT NULL,
    auc            NUMERIC(5,4) NOT NULL,
    precision_high NUMERIC(5,4) NOT NULL,             -- precisão em score ≥ high_cut
    recall_high    NUMERIC(5,4) NOT NULL,             -- fração de pares decididos pela faixa alta
    precision_low  NUMERIC(5,4) NOT NULL,             -- precisão (de "não é") em score ≤ low_cut
    high_cut       NUMERIC(5,4) NOT NULL,
    low_cut        NUMERIC(5,4) NOT NULL,
    is_active      BOOLEAN NOT NULL DEFAULT FALSE,
    trained_at     TIMESTAMPTZ NOT NULL DEFAULT now()
);
```

### 3. Options — `Learning/LearningOptions.cs`

```csharp
public sealed class LearningOptions
{
    public const string Section = "Matching:Learning";
    public int MinLabels { get; set; } = 2_000;
    public double HoldoutFraction { get; set; } = 0.2;
    public double MinPrecisionHigh { get; set; } = 0.97;   // gate de promoção
    public double MinPrecisionLow { get; set; } = 0.97;
    public double MinAuc { get; set; } = 0.90;
    public double MinCoverage { get; set; } = 0.25;        // faixa alta+baixa deve cobrir ≥ 25% do holdout, senão não compensa
    public string ModelsDirectory { get; set; } = "/data/models";
    public bool FastPathEnabled { get; set; } = false;     // chave geral; o gate só promove, ativar é decisão humana via config
}
```

### 4. Features — `Learning/MatchFeatures.cs`

```csharp
public sealed class MatchFeatures
{
    public float Cosine { get; set; }            // similarity_score
    public float LlmConfidence { get; set; }     // NÃO usada no treino do fast-path (não existe em tempo de inferência); mantida só para relatório
    public float MatchedAttributes { get; set; }
    public float PriceRatio { get; set; }        // clamp [0, 20]; 0 quando desconhecido + flag
    public float PriceRatioKnown { get; set; }
    public float TokenJaccard { get; set; }
    public float TitleLenRatio { get; set; }     // len(listing)/len(supplier)
    public bool Label { get; set; }
}

public sealed class MatchPrediction
{
    [ColumnName("PredictedLabel")] public bool IsSame { get; set; }
    public float Probability { get; set; }
    public float Score { get; set; }
}
```

### 5. Exportador — `Learning/MatchLabelExporter.cs`

```csharp
public sealed class MatchLabelExporter(IDbContextFactory<AppDbContext> factory)
{
    public async Task<List<MatchFeatures>> ExportAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // último rótulo humano por par vence; ignora source != human para o treino
        var rows = await db.MatchLabels.AsNoTracking()
            .Where(l => l.Source == "human")
            .GroupBy(l => new { l.SupplierProductId, l.MarketplaceListingId })
            .Select(g => g.OrderByDescending(l => l.LabeledAt).First())
            .ToListAsync(ct);

        return rows.Select(l => new MatchFeatures
        {
            Cosine = (float)(l.SimilarityScore ?? 0),
            LlmConfidence = (float)(l.LlmConfidence ?? 0),
            MatchedAttributes = l.MatchedAttributes ?? 0,
            PriceRatio = (float)Math.Clamp((double)(l.PriceRatio ?? 0), 0, 20),
            PriceRatioKnown = l.PriceRatio is null ? 0f : 1f,
            TokenJaccard = (float)(l.TokenJaccard ?? 0),
            TitleLenRatio = l.SupplierTitle.Length == 0 ? 1f : (float)l.ListingTitle.Length / l.SupplierTitle.Length,
            Label = l.Label
        }).ToList();
    }
}
```

### 6. Treino e avaliação — `Learning/MatchModelTrainer.cs`

```csharp
public sealed record TrainingReport(string Version, int TrainRows, int HoldoutRows, double Auc,
    double HighCut, double PrecisionHigh, double CoverageHigh,
    double LowCut, double PrecisionLow, double CoverageLow, string ModelPath)
{
    public double Coverage => CoverageHigh + CoverageLow;
}

public sealed class MatchModelTrainer(IOptions<LearningOptions> opt, ILogger<MatchModelTrainer> log)
{
    private static readonly string[] FeatureCols =
        [nameof(MatchFeatures.Cosine), nameof(MatchFeatures.MatchedAttributes), nameof(MatchFeatures.PriceRatio),
         nameof(MatchFeatures.PriceRatioKnown), nameof(MatchFeatures.TokenJaccard), nameof(MatchFeatures.TitleLenRatio)];

    public TrainingReport Train(IReadOnlyList<MatchFeatures> all, string version, int seed = 42)
    {
        var o = opt.Value;
        var ml = new MLContext(seed);
        var data = ml.Data.LoadFromEnumerable(all);
        var split = ml.Data.TrainTestSplit(data, testFraction: o.HoldoutFraction, samplingKeyColumnName: null, seed: seed);

        var pipeline = ml.Transforms.Concatenate("Features", FeatureCols)
            .Append(ml.Transforms.NormalizeMinMax("Features"))
            .Append(ml.BinaryClassification.Trainers.FastTree(
                labelColumnName: nameof(MatchFeatures.Label), featureColumnName: "Features",
                numberOfLeaves: 16, numberOfTrees: 200, minimumExampleCountPerLeaf: 10, learningRate: 0.1));

        var model = pipeline.Fit(split.TrainSet);
        var scored = model.Transform(split.TestSet);
        var metrics = ml.BinaryClassification.Evaluate(scored, labelColumnName: nameof(MatchFeatures.Label));

        // calibração por faixa: encontra o menor high_cut com precisão ≥ MinPrecisionHigh e o maior low_cut com precisão(neg) ≥ MinPrecisionLow
        var preds = ml.Data.CreateEnumerable<MatchPrediction>(scored, reuseRowObject: false)
            .Zip(ml.Data.CreateEnumerable<MatchFeatures>(split.TestSet, reuseRowObject: false), (p, f) => (p.Probability, f.Label)).ToList();

        var (highCut, precHigh, covHigh) = FindCut(preds, o.MinPrecisionHigh, positive: true);
        var (lowCut, precLow, covLow) = FindCut(preds, o.MinPrecisionLow, positive: false);

        Directory.CreateDirectory(o.ModelsDirectory);
        var path = Path.Combine(o.ModelsDirectory, $"match-clf-{version}.zip");
        ml.Model.Save(model, data.Schema, path);

        var report = new TrainingReport(version, (int)split.TrainSet.GetRowCount()!, preds.Count, metrics.AreaUnderRocCurve,
            highCut, precHigh, covHigh, lowCut, precLow, covLow, path);
        log.LogInformation("Treino {V}: AUC={Auc:F3} high≥{Hc:F2} (prec {Ph:P1}, cov {Ch:P1}) low≤{Lc:F2} (prec {Pl:P1}, cov {Cl:P1})",
            version, report.Auc, highCut, precHigh, covHigh, lowCut, precLow, covLow);
        return report;
    }

    /// Varre cortes de 0.50→0.99 (ou 0.50→0.01) e devolve o corte mais permissivo que ainda satisfaz a precisão mínima.
    internal static (double cut, double precision, double coverage) FindCut(List<(float P, bool L)> preds, double minPrecision, bool positive)
    {
        var best = (cut: positive ? 1.01 : -0.01, precision: 0.0, coverage: 0.0);
        for (var c = 0.50; c <= 0.99 + 1e-9; c += 0.01)
        {
            var cut = positive ? c : 1 - c;
            var bucket = positive ? preds.Where(x => x.P >= cut).ToList() : preds.Where(x => x.P <= cut).ToList();
            if (bucket.Count < 30) continue;                           // evita precisão 100% em 3 exemplos
            var prec = positive ? bucket.Count(x => x.L) / (double)bucket.Count : bucket.Count(x => !x.L) / (double)bucket.Count;
            var cov = bucket.Count / (double)preds.Count;
            if (prec >= minPrecision && cov > best.coverage) best = (cut, prec, cov);
        }
        return best;
    }
}
```

### 7. Gate e registro — `Learning/ModelGate.cs`

```csharp
public sealed class ModelGate(IDbContextFactory<AppDbContext> factory, IOptions<LearningOptions> opt, ILogger<ModelGate> log)
{
    public async Task<bool> TryPromoteAsync(TrainingReport r, CancellationToken ct)
    {
        var o = opt.Value;
        var ok = r.Auc >= o.MinAuc && r.PrecisionHigh >= o.MinPrecisionHigh && r.PrecisionLow >= o.MinPrecisionLow && r.Coverage >= o.MinCoverage;

        await using var db = await factory.CreateDbContextAsync(ct);
        db.MatchModels.Add(new MatchModel
        {
            Version = r.Version, Path = r.ModelPath, TrainRows = r.TrainRows, HoldoutRows = r.HoldoutRows, Auc = (decimal)r.Auc,
            PrecisionHigh = (decimal)r.PrecisionHigh, RecallHigh = (decimal)r.CoverageHigh, PrecisionLow = (decimal)r.PrecisionLow,
            HighCut = (decimal)r.HighCut, LowCut = (decimal)r.LowCut, IsActive = ok
        });
        if (ok)
            await db.MatchModels.Where(m => m.IsActive && m.Version != r.Version).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsActive, false), ct);
        await db.SaveChangesAsync(ct);

        log.Log(ok ? LogLevel.Information : LogLevel.Warning, "Modelo {V} {Result} (AUC {Auc:F3}, precHigh {Ph:P1}, precLow {Pl:P1}, cov {Cov:P1})",
            r.Version, ok ? "PROMOVIDO" : "reprovado no gate", r.Auc, r.PrecisionHigh, r.PrecisionLow, r.Coverage);
        return ok;
    }
}
```

### 8. Juiz rápido (decorator) — `Learning/FastPathMatchJudge.cs`

```csharp
public sealed class FastPathMatchJudge(
    IMatchJudge inner,                                      // LlmMatchJudge
    ActiveModelProvider models,                             // carrega o .zip ativo; recarrega a cada 10 min
    ITitleNormalizer normalizer,
    IOptions<LearningOptions> opt) : IMatchJudge
{
    public async Task<JudgeOutcome> JudgeAsync(JudgeInput i, CancellationToken ct)
    {
        if (!opt.Value.FastPathEnabled || models.Current is not { } m) return await inner.JudgeAsync(i, ct);

        var f = BuildFeatures(i, m.Context);                 // exige Cosine e MatchedAttributes no JudgeInput (ver passo 9)
        var p = m.Engine.Predict(f);

        if (p.Probability >= m.HighCut)
        {
            LearningMetrics.FastPath.Add(1, new("decision", "same"));
            return new(new MatchVerdict(true, Math.Round(p.Probability, 3), [], "Decidido pelo classificador ML.NET (faixa de alta confiança)."), false, 0, 0);
        }
        if (p.Probability <= m.LowCut)
        {
            LearningMetrics.FastPath.Add(1, new("decision", "different"));
            return new(new MatchVerdict(false, Math.Round(1 - p.Probability, 3), ["classificador: baixa probabilidade"], "Descartado pelo classificador ML.NET."), false, 0, 0);
        }
        LearningMetrics.FastPath.Add(1, new("decision", "defer"));
        return await inner.JudgeAsync(i, ct);              // zona cinza → LLM
    }

    private MatchFeatures BuildFeatures(JudgeInput i, MLContext _)
    {
        var a = normalizer.Normalize(i.SupplierTitle).Tokens.ToHashSet();
        var b = normalizer.Normalize(i.ListingTitle).Tokens.ToHashSet();
        var jac = a.Count + b.Count == 0 ? 0f : (float)a.Intersect(b).Count() / a.Union(b).Count();
        var known = i.LandedCostBrl > 0;
        return new MatchFeatures
        {
            Cosine = (float)i.Cosine, MatchedAttributes = i.MatchedAttributes,
            PriceRatio = known ? (float)Math.Clamp((double)(i.ListingPriceBrl / i.LandedCostBrl), 0, 20) : 0f, PriceRatioKnown = known ? 1f : 0f,
            TokenJaccard = jac, TitleLenRatio = i.SupplierTitle.Length == 0 ? 1f : (float)i.ListingTitle.Length / i.SupplierTitle.Length
        };
    }
}

public sealed class ActiveModelProvider(IDbContextFactory<AppDbContext> factory, ILogger<ActiveModelProvider> log) : IHostedService, IDisposable
{
    public sealed record Loaded(MLContext Context, PredictionEngine<MatchFeatures, MatchPrediction> Engine, double HighCut, double LowCut, string Version);
    public Loaded? Current { get; private set; }
    private Timer? _timer;

    public Task StartAsync(CancellationToken ct) { _timer = new Timer(_ => _ = ReloadAsync(), null, TimeSpan.Zero, TimeSpan.FromMinutes(10)); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) { _timer?.Change(Timeout.Infinite, 0); return Task.CompletedTask; }
    public void Dispose() => _timer?.Dispose();

    private async Task ReloadAsync()
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            var m = await db.MatchModels.AsNoTracking().FirstOrDefaultAsync(x => x.IsActive);
            if (m is null) { Current = null; return; }
            if (Current?.Version == m.Version) return;
            var ml = new MLContext();
            var model = ml.Model.Load(m.Path, out _);
            Current = new(ml, ml.Model.CreatePredictionEngine<MatchFeatures, MatchPrediction>(model), (double)m.HighCut, (double)m.LowCut, m.Version);
            log.LogInformation("Modelo de match {V} carregado (high≥{H:F2}, low≤{L:F2})", m.Version, m.HighCut, m.LowCut);
        }
        catch (Exception ex) { log.LogError(ex, "Falha ao carregar modelo ativo; fast-path desativado"); Current = null; }
    }
}
```

> `PredictionEngine` não é thread-safe; como o provider troca a instância inteira e o consumer tem `ConcurrentMessageLimit = 4`, usar `lock` simples em `Predict` ou `PredictionEnginePool` de `Microsoft.Extensions.ML`. Escolha: `lock` (menos infraestrutura); trocar por pool se a latência aparecer nas métricas.

### 9. Ajustes no `JudgeInput` (03-05) e no engine (03-06)

Adicionar `double Cosine` e `int MatchedAttributes` ao `JudgeInput`; o engine passa `c.Similarity` e `rule.MatchedAttributes`. Registrar o decorator:

```csharp
s.AddScoped<LlmMatchJudge>();
s.AddScoped<IMatchJudge>(sp => new FastPathMatchJudge(sp.GetRequiredService<LlmMatchJudge>(), sp.GetRequiredService<ActiveModelProvider>(),
    sp.GetRequiredService<ITitleNormalizer>(), sp.GetRequiredService<IOptions<LearningOptions>>()));
s.AddSingleton<ActiveModelProvider>(); s.AddHostedService(sp => sp.GetRequiredService<ActiveModelProvider>());
```

`product_match.method` recebe `"embedding+mlnet"` quando o veredito veio do fast-path (engine inspeciona `Rationale` prefixado ou, melhor, `JudgeOutcome` ganha `string Source` = `llm|cache|mlnet`).

### 10. Job semanal — `ChinaMarket.Web/Jobs/MatchModelTrainingJob.cs`

```csharp
public sealed class MatchModelTrainingJob(MatchLabelExporter exporter, MatchModelTrainer trainer, ModelGate gate,
                                          IOptions<LearningOptions> opt, ILogger<MatchModelTrainingJob> log)
{
    [DisableConcurrentExecution(1800)]
    public async Task RunAsync(CancellationToken ct)
    {
        var rows = await exporter.ExportAsync(ct);
        var pos = rows.Count(r => r.Label);
        if (rows.Count < opt.Value.MinLabels || pos < 200 || rows.Count - pos < 200)
        { log.LogInformation("Treino adiado: {N} rótulos ({P} positivos); mínimo {Min}", rows.Count, pos, opt.Value.MinLabels); return; }

        var version = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH-mm");
        var report = trainer.Train(rows, version);
        await gate.TryPromoteAsync(report, ct);
        ThresholdAdvisor.Log(rows, log);   // sugere novos AutoThreshold/ReviewThreshold com base na precisão do LLM por faixa de confiança (só relatório)
    }
}
// Program.cs: RecurringJob.AddOrUpdate<MatchModelTrainingJob>("match-model-training", j => j.RunAsync(CancellationToken.None), "0 3 * * 1"); // segunda 03:00 UTC
```

`ThresholdAdvisor`: agrupa `LlmConfidence` em faixas de 0.05 e loga a precisão humana por faixa; se a precisão em [0.90, 0.95) cair abaixo de 0.95, o log sugere subir `AutoThreshold`. A alteração em `appsettings` é humana.

## Critérios de aceite

- **Given** 3.000 rótulos sintéticos onde `Label = Cosine > 0.88 && MatchedAttributes ≥ 2 && PriceRatio ∈ [1, 6]` com 5% de ruído **When** `Train` **Then** AUC ≥ 0.95, `PrecisionHigh ≥ 0.97`, `Coverage ≥ 0.25`, arquivo `.zip` criado, `TryPromoteAsync` retorna `true` e `match_model.is_active = true` (anterior desativado).
- **Given** rótulos aleatórios (sem sinal) **Then** AUC ≈ 0.5, `FindCut` não encontra corte (coverage 0), gate reprova, modelo salvo com `is_active = false`.
- **Given** 1.500 rótulos **When** job roda **Then** treino adiado e nenhum modelo gravado.
- **Given** modelo ativo com `HighCut = 0.93` e `FastPathEnabled = true` **When** par com `Probability = 0.96` **Then** `JudgeAsync` devolve `IsSameProduct = true` sem invocar o `IMatchJudge` interno; `Probability = 0.60` **Then** delega ao interno.
- **Given** `FastPathEnabled = false` **Then** sempre delega (modelo carregado é ignorado).
- **Given** arquivo do modelo ausente em disco **Then** `ActiveModelProvider.Current == null`, erro logado, pipeline segue 100% LLM.
- `FindCut` ignora buckets com < 30 exemplos.

## Testes

- `MatchModelTrainerTests` (`Category=Matching`) — gerador sintético com `Random(42)`; treino em < 10 s; asserts de AUC/precisão/coverage; `FindCutTests` com listas construídas à mão (precisão exata, regra dos 30).
- `ModelGateTests` — Testcontainers Postgres: promove/reprova; só um `is_active`.
- `FastPathMatchJudgeTests` — `ActiveModelProvider` substituído por fake com modelo treinado em 200 linhas no próprio teste; `IMatchJudge` interno é NSubstitute, verifica `Received()`/`DidNotReceive()`.
- `MatchLabelExporterTests` — último rótulo por par vence; `source != human` ignorado.
- `MatchModelTrainingJobTests` — adia com poucos rótulos.

## Definition of Done

- [ ] Migration `AddMatchModel`; `DbSet<MatchModel>`.
- [ ] Build e testes verdes; treino sintético roda no CI em < 30 s.
- [ ] `match-model-training` agendado no Hangfire; primeiro relatório de treino (mesmo "adiado") visível no Seq.
- [ ] `Matching:Learning` em `appsettings.json` com `FastPathEnabled=false`.
- [ ] `product_match.method = "embedding+mlnet"` gravado para decisões do fast-path; métrica `match_fastpath_total{decision}`.
- [ ] Documento curto no README do Matching: como ativar o fast-path, como reverter (`UPDATE match_model SET is_active=false`).

## Riscos e observações

- **Dataset enviesado**: os rótulos vêm só da faixa `review` (0.70–0.89), logo o modelo aprende a zona cinza e pouco sobre os extremos. Mitigação: (a) amostrar 5% dos `auto` e 5% dos `rejected` pelo LLM para revisão humana ("auditoria") — adicionar filtro na página 03-07 (backlog curto); (b) o gate de coverage impede promoção inútil.
- **Drift**: catálogo muda (novos modelos de drone, novos iPhones). Retreino semanal + versionamento + reversão por flag cobrem; monitorar a precisão do fast-path com a auditoria acima.
- **Features vazam o LLM?** `LlmConfidence` existe nos rótulos mas **não** entra em `FeatureCols`, pois no fast-path o LLM não é chamado. Teste garante que a coluna não está no pipeline.
- **Tamanho mínimo**: FastTree com < 2.000 exemplos e 6 features overfita; `minimumExampleCountPerLeaf: 10` e holdout de 20% mitigam; manter `MinLabels`.

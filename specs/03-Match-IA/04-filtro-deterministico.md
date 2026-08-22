# 04 — Filtro Determinístico de Atributos (AttributeRuleFilter)

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 02-05 (MarginCalculator / landed cost), 03-01 (atributos), 03-02 (ListingCandidate) |
| Estimativa | 1,5d |
| Status | todo |

## Objetivo

Implementar o **Estágio 4** do funil (§3.2): um filtro 100% determinístico, sem I/O, que recebe os atributos do produto do fornecedor, os atributos do anúncio candidato e os preços, e devolve **Passa / Rejeita + motivo**. É o guarda-corpo contra alucinação do LLM e a principal alavanca de custo (elimina ~70% dos pares antes de gastar tokens).

## Contexto

§3.2 Estágio 4: "Regras rígidas: modelo extraído deve coincidir se ambos tiverem; capacidade/compatibilidade não podem conflitar; faixa de preço plausível (`preço_ml > landed_cost × 0.6`). Elimina ~70% dos falsos positivos antes de gastar tokens." §9: "Falso positivo no match → compra errada; mitigação: filtro determinístico + LLM + revisão humana". Regra do agente matching-ai: "`AttributeRuleFilter` é 100% testável sem rede; cubra conflito de modelo, capacidade, preço implausível, kit vs unidade".

## Escopo

**Dentro**
- `IAttributeRuleFilter`, `AttributeRuleFilter`, `RuleResult`, `RuleFilterOptions`.
- Regras: `ModelConflict`, `CapacityConflict`, `CompatibilityConflict`, `KitVsUnit`, `PriceImplausible`, `BrandConflict`, `ProductTypeConflict`.
- Matriz de testes completa.
- Métricas por regra (qual regra mais rejeita).

**Fora**
- Cálculo do `landed_cost` (vem de `MarginCalculator`, 02-05; o filtro recebe o valor pronto).
- Aprendizado de pesos (03-08).

## Tarefas

### 1. Options — `src/ChinaMarket.Matching/Rules/RuleFilterOptions.cs`

```csharp
public sealed class RuleFilterOptions
{
    public const string Section = "Matching:Rules";
    public double MinPriceRatio { get; set; } = 0.60;     // preço_ml > landed_cost × 0.60
    public double MaxPriceRatio { get; set; } = 15.0;     // preço_ml < landed_cost × 15 (evita item errado muito caro)
    public double CapacityTolerance { get; set; } = 0.05; // 10000 vs 10400 mAh → tolera 5%
    public bool EnforceBrand { get; set; } = true;
    public bool EnforceProductType { get; set; } = true;
}
```

### 2. Resultado — `Rules/RuleResult.cs`

```csharp
public enum RuleCode
{
    None, ModelConflict, CapacityConflict, CompatibilityConflict, KitVsUnit,
    PriceTooLow, PriceTooHigh, BrandConflict, ProductTypeConflict
}

public sealed record RuleResult(bool Passes, RuleCode Code, string? Detail, int MatchedAttributes)
{
    public static RuleResult Pass(int matched) => new(true, RuleCode.None, null, matched);
    public static RuleResult Fail(RuleCode code, string detail) => new(false, code, detail, 0);
}
```

`MatchedAttributes` (nº de atributos coincidentes) é reaproveitado como feature pelo ML.NET (03-08) e gravado em `llm_rationale.matched_attributes`.

### 3. Interface e implementação — `Rules/AttributeRuleFilter.cs`

```csharp
public interface IAttributeRuleFilter
{
    RuleResult Evaluate(ProductAttributes supplier, ProductAttributes listing, decimal landedCostBrl, decimal listingPriceBrl);
}

public sealed class AttributeRuleFilter(IOptions<RuleFilterOptions> options) : IAttributeRuleFilter
{
    private readonly RuleFilterOptions _o = options.Value;

    public RuleResult Evaluate(ProductAttributes s, ProductAttributes l, decimal landedCostBrl, decimal listingPriceBrl)
    {
        var matched = 0;

        // R1 — tipo de produto: se ambos conhecidos e diferentes → rejeita (capinha ≠ película)
        if (_o.EnforceProductType && s.ProductType is not null && l.ProductType is not null)
        {
            if (s.ProductType != l.ProductType)
                return RuleResult.Fail(RuleCode.ProductTypeConflict, $"{s.ProductType} ≠ {l.ProductType}");
            matched++;
        }

        // R2 — modelo: coincide se ambos tiverem. "e88 pro" vs "e88" → conflito (variante diferente)
        if (s.Model is not null && l.Model is not null)
        {
            if (!ModelEquals(s.Model, l.Model))
                return RuleResult.Fail(RuleCode.ModelConflict, $"{s.Model} ≠ {l.Model}");
            matched++;
        }

        // R3 — capacidade (mAh) com tolerância
        if (s.CapacityMah is { } sc && l.CapacityMah is { } lc)
        {
            var diff = Math.Abs(sc - lc) / (double)Math.Max(sc, lc);
            if (diff > _o.CapacityTolerance)
                return RuleResult.Fail(RuleCode.CapacityConflict, $"{sc}mAh ≠ {lc}mAh");
            matched++;
        }

        // R4 — compatibilidade: se ambos listam e não há interseção → conflito.
        //      "iphone 15 pro" ⊄ "iphone 15 pro max" (tamanhos diferentes) → conflito.
        if (s.Compatibility.Count > 0 && l.Compatibility.Count > 0)
        {
            if (!s.Compatibility.Intersect(l.Compatibility, StringComparer.Ordinal).Any())
                return RuleResult.Fail(RuleCode.CompatibilityConflict,
                    $"[{string.Join(',', s.Compatibility)}] ∩ [{string.Join(',', l.Compatibility)}] = ∅");
            matched++;
        }

        // R5 — kit vs unidade: quantidades conhecidas e diferentes → rejeita.
        //      Só um lado com quantidade > 1 e o outro sem quantidade → rejeita (unidade vs kit 3).
        //      "N baterias" é acessório do kit (drone), não multiplicidade: só compara quando AMBOS informam baterias.
        var sq = s.Quantity ?? 1; var lq = l.Quantity ?? 1;
        var sameKind = s.QuantityKind == l.QuantityKind;
        var kitVsNull = (s.QuantityKind, l.QuantityKind) is ("kit", null) or (null, "kit");
        if (sameKind || kitVsNull)
        {
            if (sq != lq)
                return RuleResult.Fail(RuleCode.KitVsUnit, $"qtd {sq} ({s.QuantityKind ?? "un"}) ≠ {lq} ({l.QuantityKind ?? "un"})");
            if (s.Quantity is not null && l.Quantity is not null) matched++;
        }
        // kinds diferentes ("2 baterias" vs null, "2 baterias" vs "kit 2") → deixa o LLM decidir, não rejeita.

        // R6 — marca: ambas conhecidas e diferentes → rejeita (jbl ≠ lenovo)
        if (_o.EnforceBrand && s.Brand is not null && l.Brand is not null)
        {
            if (s.Brand != l.Brand) return RuleResult.Fail(RuleCode.BrandConflict, $"{s.Brand} ≠ {l.Brand}");
            matched++;
        }

        // R7 — faixa de preço plausível
        if (landedCostBrl > 0)
        {
            var ratio = (double)(listingPriceBrl / landedCostBrl);
            if (ratio <= _o.MinPriceRatio)
                return RuleResult.Fail(RuleCode.PriceTooLow, $"preço ML R${listingPriceBrl} ≤ {_o.MinPriceRatio:P0} do landed R${landedCostBrl}");
            if (ratio >= _o.MaxPriceRatio)
                return RuleResult.Fail(RuleCode.PriceTooHigh, $"preço ML R${listingPriceBrl} ≥ {_o.MaxPriceRatio}× landed R${landedCostBrl}");
        }

        // tecnologia não é critério de rejeição (títulos do ML omitem muito), mas conta como atributo coincidente
        matched += s.Tech.Intersect(l.Tech).Count() > 0 ? 1 : 0;

        return RuleResult.Pass(matched);
    }

    /// "e88 pro" == "e88 pro"; "e88" != "e88 pro"; "lp40 pro" == "lp40pro"; "f9" == "f9-5"? não (variante) → false
    internal static bool ModelEquals(string a, string b)
    {
        static string Norm(string m) => m.Replace(" ", "").Replace("-", "");
        return Norm(a) == Norm(b);
    }
}
```

### 4. Adapter para o pipeline — `Rules/RuleFilterExtensions.cs`

```csharp
public static class RuleFilterExtensions
{
    public static RuleResult Evaluate(this IAttributeRuleFilter f, NormalizedTitle supplier, ListingCandidate c, decimal landedCostBrl)
    {
        var listingAttrs = JsonSerializer.Deserialize<ProductAttributes>(c.AttributesJson, JsonOpts.Default) ?? ProductAttributes.Empty;
        return f.Evaluate(supplier.Attributes, listingAttrs, landedCostBrl, c.CurrentPriceBrl);
    }
}
```

### 5. Métricas — `Rules/RuleMetrics.cs`

`Counter<long> rule_filter_total` com tags `result=pass|fail`, `code=<RuleCode>`. O pipeline (03-06) incrementa após cada `Evaluate`.

### 6. DI

```csharp
public static IServiceCollection AddRuleFilter(this IServiceCollection s, IConfiguration cfg) => s
    .Configure<RuleFilterOptions>(cfg.GetSection(RuleFilterOptions.Section))
    .AddSingleton<IAttributeRuleFilter, AttributeRuleFilter>();
```

## Critérios de aceite

- **Given** fornecedor `{drone, e88 pro}` e listing `{drone, e88 pro, 2 baterias}` com landed R$ 120 e preço ML R$ 299 **When** `Evaluate` **Then** `Passes == true`, `MatchedAttributes ≥ 2`. Observação: "2 baterias" no listing vs. nenhuma quantidade no fornecedor **não** é `KitVsUnit` — quantidade de baterias é acessório do kit, não multiplicidade do produto; por isso `QuantityKind == "baterias"` de um lado e `null` do outro cai no ramo "deixa o LLM decidir" (matriz linha 11).
- **Given** `{drone, e88 pro}` vs `{drone, e99 pro}` **Then** `Fail(ModelConflict)`.
- **Given** `{powerbank, 10000 mAh}` vs `{powerbank, 20000 mAh}` **Then** `Fail(CapacityConflict)`; vs `10400 mAh` **Then** passa (4% < 5%).
- **Given** `{capinha, [iphone 15 pro max]}` vs `{capinha, [iphone 15 pro]}` **Then** `Fail(CompatibilityConflict)`.
- **Given** `{pelicula, kit 3}` vs `{pelicula}` (sem quantidade) **Then** `Fail(KitVsUnit)`.
- **Given** landed R$ 100 e preço ML R$ 55 **Then** `Fail(PriceTooLow)`; R$ 61 passa; R$ 1.600 `Fail(PriceTooHigh)`.
- **Given** `{fone, jbl}` vs `{fone, lenovo}` **Then** `Fail(BrandConflict)`; com `EnforceBrand=false` passa.
- **Given** `{capinha}` vs `{pelicula}` **Then** `Fail(ProductTypeConflict)`.
- `Evaluate` nunca lança exceção para `ProductAttributes.Empty` de qualquer lado; `Empty × Empty` com preço plausível → `Pass(0)`.
- Execução < 5 µs por par (sem alocações relevantes além de strings de detalhe em falha).

## Testes

`tests/ChinaMarket.UnitTests/Matching/AttributeRuleFilterTests.cs` — `[Trait("Category","Matching")]`. Matriz como `[Theory]`/`InlineData` ou builder fluente `Attrs.Of(type: "drone", model: "e88 pro")`:

| # | Fornecedor | Listing | landed / preço | Esperado |
|---|---|---|---|---|
| 1 | drone, e88 pro | drone, e88 pro | 120 / 299 | Pass, matched ≥ 2 |
| 2 | drone, e88 pro | drone, e88 | 120 / 299 | ModelConflict |
| 3 | drone, e88 pro | drone, e99 pro | 120 / 299 | ModelConflict |
| 4 | drone, e88 pro | drone, (sem modelo) | 120 / 299 | Pass |
| 5 | fone, lp40 pro | fone, lp40pro | 40 / 89 | Pass (normalização de espaço) |
| 6 | powerbank, 10000 | powerbank, 20000 | 60 / 120 | CapacityConflict |
| 7 | powerbank, 10000 | powerbank, 10400 | 60 / 120 | Pass |
| 8 | capinha, [iphone 15 pro max] | capinha, [iphone 15 pro] | 15 / 39 | CompatibilityConflict |
| 9 | capinha, [iphone 15 pro max] | capinha, [iphone 15 pro max, iphone 15 plus] | 15 / 39 | Pass |
| 10 | pelicula, kit 3 | pelicula, (sem qtd) | 10 / 25 | KitVsUnit |
| 11 | drone, e88 pro | drone, e88 pro, 2 baterias | 120 / 299 | Pass (kinds diferentes → LLM) |
| 12 | drone, e88 pro, 2 baterias | drone, e88 pro, 3 baterias | 120 / 299 | KitVsUnit |
| 13 | pelicula, kit 2 | pelicula, kit 2 | 10 / 25 | Pass, matched inclui qtd |
| 14 | fone, jbl | fone, lenovo | 40 / 89 | BrandConflict |
| 15 | fone, jbl | fone, lenovo (EnforceBrand=false) | 40 / 89 | Pass |
| 16 | capinha | pelicula | 15 / 39 | ProductTypeConflict |
| 17 | qualquer | qualquer | 100 / 55 | PriceTooLow |
| 18 | qualquer | qualquer | 100 / 60.00 | PriceTooLow (≤, limite inclusivo) |
| 19 | qualquer | qualquer | 100 / 60.01 | Pass |
| 20 | qualquer | qualquer | 100 / 1600 | PriceTooHigh |
| 21 | Empty | Empty | 100 / 150 | Pass, matched 0 |
| 22 | qualquer | qualquer | 0 / 150 | Pass (landed desconhecido não rejeita) |
| 23 | fone, tech [tws, bt5.3] | fone, tech [tws] | 40 / 89 | Pass, matched inclui tech |

Também: `ModelEqualsTests` (tabela de pares), teste de ordem das regras (tipo antes de modelo: `{capinha, a54}` vs `{pelicula, a54}` → `ProductTypeConflict`, não `Pass`), e teste de `RuleFilterExtensions` com `AttributesJson` malformado → trata como `Empty`.

## Definition of Done

- [ ] 23 linhas da matriz implementadas e verdes; cobertura de `AttributeRuleFilter` = 100% de linhas.
- [ ] Nenhuma dependência além de `Microsoft.Extensions.Options` no namespace `Rules`.
- [ ] `Matching:Rules` em `appsettings.json` com os defaults acima.
- [ ] Métrica `rule_filter_total` exposta; dashboard Ops (Fase 4/6) poderá mostrar top-3 regras de rejeição.
- [ ] `RuleResult.Code/Detail` serializados em `product_match.llm_rationale.rule` pelo pipeline (03-06) também quando rejeitado (para auditoria).

## Riscos e observações

- **Atributos mal extraídos** (03-01) viram falsos negativos aqui. Mitigação: regras só atuam quando **ambos** os lados têm o atributo; monitorar `rule_filter_total{code}` e amostrar 50 rejeições/semana para revisão manual.
- **Landed cost desconhecido** (frete não estimado) desliga a regra de preço; o LLM e a revisão humana cobrem.
- **Preço do ML com frete embutido** distorce a razão; tolerância de 0.60 já considera isso. Ajustar via `appsettings`, nunca no código.
- Regras intencionalmente **não** rejeitam por cor (vendedores listam várias cores em um anúncio) nem por tecnologia (ML omite); esses sinais ficam para o LLM.

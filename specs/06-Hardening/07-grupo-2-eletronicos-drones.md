# 07 — Habilitar Grupo 2: Eletrônicos em Alta (drones E88/E99/K3 e gadgets)

| Campo | Valor |
|---|---|
| Fase | 06 — Hardening |
| Agente | matching-ai + dotnet-core-data |
| Depende de | 01-01 (scrapers fornecedores), 02-02 (MarginCalculator/`tax_rule`/`fee_rule`), 02-04 (API ML + Shopee), 03-01 (normalizador/`AttributeExtractor`), 03-03 (`AttributeRuleFilter`), 04-01 (grid de oportunidades com filtro de grupo) |
| Estimativa | 3d |
| Status | todo |

## Objetivo

Ligar o segundo grupo de produtos previsto em §0 e §8 (*Eletrônicos em Alta*: drones de entrada E88/E99/K3/LS-S171, mini projetores, smartwatches genéricos, caixas de som TWS, câmeras IP) sem degradar a precisão do Grupo 1. Isso exige: categorias e keywords de busca novas; extensão do `AttributeExtractor` para modelo de drone, número de baterias, câmera (simples/dupla), resolução (720p/1080p/4K), tempo de voo, dobrável, WiFi/FPV; regras fiscais/logísticas por **peso e volume** (frete cobrado pelo maior entre peso real e cubado; faixa de II por valor da remessa); regras de match específicas do grupo (kit de baterias é atributo crítico; "4K" de marketing vs. sensor real não é); e validação de margem com exemplos numéricos reproduzíveis em teste.

## Contexto (trechos da arquitetura relevantes)

- §0: grupos *Acessórios Mobile* e *Eletrônicos em Alta*; §8 Fase 6: "Grupo 2 (drones)".
- §2.1 `CATEGORY { name, group "mobile_acc|hot_electronics", keywords jsonb }`; `SUPPLIER_PRODUCT.weight_kg`, `shipping_estimate_brl`, `attributes jsonb`.
- §2.3 fórmula: "frete_unit_brl = frete_estimado / qty (Rakumart: consolidado por kg; AliExpress: por item)"; "imposto = (custo+frete) × 0.60 (II Remessa Conforme, faixa > US$50) + ICMS 17% por dentro → parametrizável por UF na tabela tax_rule"; "Todas as alíquotas/comissões ficam em `tax_rule`/`fee_rule` versionada por data".
- §3.1 exemplo canônico: "Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter" ↔ "Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável".
- §3.2 Estágio 1: regex para modelo (`E88`, `E99`, `K3`), quantidade (`2 baterias`), tecnologia (`4K`); Estágio 4: "modelo extraído deve coincidir se ambos tiverem; capacidade/compatibilidade não podem conflitar; faixa de preço plausível".
- Agente `matching-ai`: thresholds em `MatchingOptions`; sinônimos/stopwords em `Resources/*.json`; `AttributeRuleFilter` 100% testável. Agente `dotnet-core-data`: `MarginCalculator` puro; regras injetadas.

## Escopo — dentro / fora

**Dentro**
- Seed de `category` para `hot_electronics` (6 categorias) com `keywords` PT/EN e `scrape_job` correspondentes (Rakumart, AliExpress, ML API, Shopee).
- `AttributeExtractor`: novos extratores `DroneModel`, `BatteryCount`, `CameraConfig`, `VideoResolution`, `FlightTimeMin`, `Foldable`, `Fpv`, `Gps`; sinônimos PT/EN/ZH do grupo.
- `AttributeRuleFilter`: perfil de regras por grupo (`RuleProfile.HotElectronics`).
- `MarginCalculator`: peso cubado, faixa de II por valor (≤ US$50 = 20%, > US$50 = 60% — ambos em `tax_rule`), `fee_rule` para categoria "Drones e acessórios" do ML (comissão diferente) e frete de saída por faixa de peso.
- Prompt few-shots do grupo (`Prompts/examples/hot_electronics.json`, 10 exemplos).
- Testes numéricos de margem (tabela abaixo) e de match.

**Fora**
- Novos sites; produtos regulados (Anatel homologação é responsabilidade do revendedor — registrar aviso na UI, não bloquear); drones > 250 g com exigência SISANT (apenas flag informativa `requires_anac_note`).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Categorias e keywords (seed + migration `Hardening_Group2Seed`)

`src/ChinaMarket.Core/Data/Seed/categories.hot_electronics.json`
```json
[
  { "name": "Drones de entrada", "group": "hot_electronics", "keywords": {
      "pt": ["drone e88 pro", "drone e99 pro", "drone k3", "drone com câmera dupla", "mini drone dobrável 4k", "drone ls-s171"],
      "en": ["e88 pro drone", "e99 pro drone", "k3 drone foldable", "mini drone dual camera 4k", "s171 drone"],
      "zh": ["e88 无人机", "折叠 无人机 双摄像头"] },
    "rules": { "weightClass": "0.3-1.2kg", "requiresAnacNote": true } },
  { "name": "Mini projetores", "group": "hot_electronics", "keywords": { "pt": ["mini projetor yg300", "projetor portátil hd wifi"], "en": ["yg300 mini projector", "portable projector 1080p wifi"] } },
  { "name": "Smartwatches genéricos", "group": "hot_electronics", "keywords": { "pt": ["smartwatch d20 y68", "smartwatch w26 pro", "relógio inteligente bluetooth chamada"], "en": ["d20 y68 smart watch", "w26 pro smartwatch", "smart watch call bluetooth"] } },
  { "name": "Caixas de som bluetooth", "group": "hot_electronics", "keywords": { "pt": ["caixa de som bluetooth tws portátil", "caixa de som charge mini"], "en": ["tws bluetooth speaker portable", "mini charge speaker"] } },
  { "name": "Câmeras IP wifi", "group": "hot_electronics", "keywords": { "pt": ["câmera ip wifi 360 a9", "mini câmera espiã wifi"], "en": ["a9 mini wifi camera", "ip camera 360 wifi 1080p"] } },
  { "name": "Gadgets diversos", "group": "hot_electronics", "keywords": { "pt": ["mini ventilador portátil", "luminária led rgb usb"], "en": ["portable mini fan", "rgb led lamp usb"] } }
]
```
Seeder idempotente (`CategorySeeder.UpsertAsync` por `(group, name)`), `scrape_job` criados com `enabled=false` (ativados na tela Operações após smoke). Cron sugerido: fornecedores `0 */8 * * *`, marketplaces `30 */12 * * *` (volume maior de keywords — respeita orçamento de 06-01).

### 2. `AttributeExtractor` — extratores do grupo

`src/ChinaMarket.Matching/Normalization/Extractors/DroneExtractors.cs`
```csharp
public sealed class DroneModelExtractor : IAttributeExtractor
{
    // E88, E88 Pro, E88 Max, E99, E99 Pro2, K3, K101 Max, LS-S171, S171, XT6, V4, E58, S89
    private static readonly Regex Rx = new(@"\b(?<model>(?:e|k|s|v|xt|ls-?s)\s?\d{2,3})(?:\s?(?<variant>pro\s?2|pro\s?max|pro|max|mini|plus))?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public string Key => "model";
    public string? Extract(string normalized)
    {
        var m = Rx.Match(normalized); if (!m.Success) return null;
        var model = m.Groups["model"].Value.Replace(" ", "").Replace("ls-s", "s").ToUpperInvariant();    // "ls-s171" → "S171"
        var variant = m.Groups["variant"].Success ? " " + m.Groups["variant"].Value.Replace(" ", "").ToUpperInvariant() : "";
        return model + variant;                                                                            // "E88 PRO"
    }
}

public sealed class BatteryCountExtractor : IAttributeExtractor
{
    private static readonly Regex Rx = new(@"\b(?<n>\d)\s?(?:baterias?|batteries|battery|bat\.?|电池)\b|\b(?:com|with|\+)\s?(?<n2>\d)\s?(?:bat)", RegexOptions.IgnoreCase);
    public string Key => "battery_count";
    public string? Extract(string s) { var m = Rx.Match(s); return m.Success ? (m.Groups["n"].Success ? m.Groups["n"].Value : m.Groups["n2"].Value) : null; }
}

public sealed class CameraConfigExtractor : IAttributeExtractor   // "dual" | "single" | null
{
    public string Key => "camera";
    public string? Extract(string s) =>
        Regex.IsMatch(s, @"c[aâ]mera dupla|dual cam|double cam|2 c[aâ]meras|双摄", RegexOptions.IgnoreCase) ? "dual"
      : Regex.IsMatch(s, @"sem c[aâ]mera|no camera|without camera", RegexOptions.IgnoreCase) ? "none"
      : Regex.IsMatch(s, @"c[aâ]mera|camera|cam\b", RegexOptions.IgnoreCase) ? "single" : null;
}

public sealed class VideoResolutionExtractor : IAttributeExtractor  // "4k" | "1080p" | "720p" | "480p"
{
    public string Key => "video_res";
    public string? Extract(string s)
    {
        if (Regex.IsMatch(s, @"\b4k\b|\b8k\b|uhd", RegexOptions.IgnoreCase)) return "4k";
        if (Regex.IsMatch(s, @"1080p|full ?hd|fhd", RegexOptions.IgnoreCase)) return "1080p";
        if (Regex.IsMatch(s, @"720p|\bhd\b", RegexOptions.IgnoreCase)) return "720p";
        return Regex.IsMatch(s, @"480p") ? "480p" : null;
    }
}
// FlightTimeExtractor: "(\d{1,2})\s?(min|minutos|minutes)" → int; FoldableExtractor: "dobr[áa]vel|foldable|折叠" → true;
// FpvExtractor: "fpv|wifi fpv" → true; GpsExtractor: "\bgps\b" → true (e "sem gps|no gps" → false)
```
Registro no `AttributeExtractorPipeline` **condicionado ao grupo** (`category.group == hot_electronics`) para não extrair "S171" de capinhas "S23 FE"… o `DroneModelExtractor` só roda quando o título também contém `drone|quadcopter|无人机` (guarda interna).

`Resources/synonyms.hot_electronics.json`: `drone ↔ quadcopter ↔ rc quadcopter ↔ 无人机`, `bateria ↔ battery ↔ 电池`, `câmera dupla ↔ dual camera ↔ 双摄`, `dobrável ↔ foldable ↔ 折叠`, `controle ↔ remote ↔ rc`, `maleta ↔ case ↔ bag ↔ 收纳包`. `Resources/stopwords.hot_electronics.json`: `hd`, `profissional`, `professional`, `toys gift`, `brinquedo presente`, `novo 2026`, `alta qualidade`, `quadricóptero iniciante`.

### 3. `AttributeRuleFilter` — perfil do grupo

`src/ChinaMarket.Matching/Rules/RuleProfiles.cs`
```csharp
public static RuleProfile HotElectronics => new(
    Critical: ["model", "battery_count", "camera"],       // conflito = rejeita
    Soft:     ["video_res", "gps", "foldable"],            // conflito = −0,10 na confiança antes do LLM; "4k" vs "1080p" não rejeita (marketing)
    PriceBand: (min: 0.6, max: 6.0),                       // preço_ml / landed_cost plausível (drone: margem alta porém kits variam)
    KitRules: [ new KitRule("battery_count", tolerance: 0) ]  // 1 bateria ≠ 2 baterias ≠ 3 baterias
);
```
Regra adicional: se um lado tem `battery_count` e o outro não, **não** rejeita — vai ao LLM com instrução de checar o kit na imagem (few-shot #4). `model` usa comparação normalizada: "E88" ≈ "E88 PRO" (variante ausente tolera), mas "E88" ≠ "E99", "E88 PRO" ≠ "E88 MAX".

Few-shots em `Prompts/examples/hot_electronics.json` (10 pares rotulados): E88 Pro 2 bat ↔ E88 Pro 2 baterias (same), E88 ↔ E99 (different), K3 1 bat ↔ K3 3 bat (different: kit), "4K" ↔ "1080p" mesmo modelo (same, differences=["resolução anunciada"]), drone com maleta ↔ sem maleta (same, kit secundário), smartwatch D20 ↔ Y68 (same, nomes alternativos — sinônimo explícito), YG300 ↔ YG300 Pro (different), A9 câmera ↔ A9 mini câmera 1080p (same), caixa "charge 3" ↔ "charge mini 3+" (different), S171 ↔ LS-S171 (same).

### 4. Regras fiscais e logísticas por peso/volume

Migration `Hardening_TaxRulesGroup2` — dados em `tax_rule`/`fee_rule` (versionadas por `valid_from`):

| Tabela | Chave | Valor | Observação |
|---|---|---|---|
| `tax_rule` | `II_REMESSA_CONFORME_ATE_50USD` | 0,20 | por remessa ≤ US$ 50 (programa Remessa Conforme) |
| `tax_rule` | `II_REMESSA_CONFORME_ACIMA_50USD` | 0,60 | > US$ 50, com dedução de US$ 20 no imposto (parâmetro `deduction_usd=20`) |
| `tax_rule` | `ICMS_SC` | 0,17 | por dentro; `ICMS_SP=0,18` etc. |
| `fee_rule` | `ML_CLASSICO_DRONES` | 0,14 + R$ 6 fixo se < R$ 79 | categoria MLB "Drones e Acessórios" |
| `fee_rule` | `ML_FRETE_SAIDA` | faixas: ≤ 0,3 kg R$ 20,90; ≤ 0,5 R$ 22,90; ≤ 1 R$ 24,90; ≤ 2 R$ 26,90 | item ≥ R$ 79 (frete grátis subsidiado) |
| `fee_rule` | `RAKUMART_FRETE_KG` | R$ 62/kg cobrado pelo maior entre real e cubado | cubagem `/6000` |
| `fee_rule` | `ALIEXPRESS_FRETE_ITEM` | usa `shipping_estimate_brl` do scrape | por item |

`src/ChinaMarket.Core/Pricing/MarginCalculator.cs` — novos parâmetros:
```csharp
public static decimal ChargeableWeightKg(decimal realKg, decimal? lengthCm, decimal? widthCm, decimal? heightCm, decimal divisor = 6000m)
{
    var volumetric = lengthCm is > 0 && widthCm is > 0 && heightCm is > 0 ? lengthCm.Value * widthCm.Value * heightCm.Value / divisor : 0m;
    return Math.Max(realKg, volumetric);
}

public MarginResult Compute(MarginInput i)
{
    var costUnit = i.PriceOrig * i.FxRate;
    var freightUnit = i.Supplier == PlatformCode.RAKUMART
        ? i.Rules.RakumartFreightPerKg * ChargeableWeightKg(i.WeightKg, i.LengthCm, i.WidthCm, i.HeightCm)   // por unidade (consolidado)
        : i.ShippingEstimateBrl;                                                                                // AliExpress por item
    var remessaUsd = (costUnit + freightUnit) * i.Qty / i.FxUsdBrl;                                             // valor da remessa em USD
    var ii = remessaUsd <= 50m ? i.Rules.IiUpTo50 * (costUnit + freightUnit)
                               : i.Rules.IiAbove50 * (costUnit + freightUnit) - (i.Rules.IiDeductionUsd * i.FxUsdBrl / i.Qty);
    ii = Math.Max(ii, 0);
    var baseIcms = costUnit + freightUnit + ii;
    var icms = baseIcms / (1 - i.Rules.IcmsRate) - baseIcms;                                                   // "por dentro"
    var landed = costUnit + freightUnit + ii + icms;
    var fee = i.SellPrice * i.Rules.MarketplaceFeeRate + (i.SellPrice < 79m ? i.Rules.MarketplaceFixedFee : 0m);
    var outbound = i.SellPrice >= 79m ? i.Rules.OutboundFreightFor(i.WeightKg) : 0m;
    var net = i.SellPrice - landed - fee - outbound;
    return new(costUnit, freightUnit, ii, icms, landed, fee, outbound, net, landed == 0 ? 0 : net / landed);
}
```
`supplier_product` ganha `length_cm`, `width_cm`, `height_cm` (migration), preenchidos pelos parsers quando o site expõe dimensões da embalagem (Rakumart expõe; AliExpress às vezes em "Especificações"); senão `null` e o cálculo usa peso real com flag `volumetric_unknown=true` exibida no grid (`MudTooltip`).

### 5. Exemplos numéricos de validação (viram testes)

Premissas: USD/BRL = 5,60; CNY/BRL = 0,78; ICMS SC 17%; ML clássico drones 14%; frete saída 0,5 kg = R$ 22,90; drone E88 Pro com 2 baterias, peso real 0,45 kg, caixa 30×20×10 cm (cubado = 6000/6000 = **1,0 kg** → cobrável 1,0 kg no Rakumart).

| # | Cenário | custo_unit | frete_unit | II | ICMS | landed | venda | taxa ML | frete saída | net | margem % |
|---|---|---|---|---|---|---|---|---|---|---|---|
| A | AliExpress, 1 un. US$ 18, frete R$ 25 (remessa US$ 22,5 ≤ 50 → II 20%) | 100,80 | 25,00 | 25,16 | 30,91 | 181,87 | 299,00 | 41,86 | 22,90 | 52,37 | **28,8%** |
| B | AliExpress, 5 un. US$ 18 (remessa US$ 112 > 50 → II 60% − dedução US$20/5) | 100,80 | 25,00 | 53,08 | 36,63 | 215,51 | 299,00 | 41,86 | 22,90 | 18,73 | **8,7%** |
| C | Rakumart, 10 un. CNY 65 (R$ 50,70), frete R$ 62 × 1,0 kg cubado (remessa US$ 201 > 50) | 50,70 | 62,00 | 56,42 | 34,64 | 203,76 | 249,00 | 34,86 | 22,90 | −12,52 | **−6,1%** |
| D | Rakumart idem C, mas caixa 25×18×8 (cubado 0,6 kg → frete R$ 37,20) e venda R$ 279 | 50,70 | 37,20 | 41,54 | 26,51 | 155,95 | 279,00 | 39,06 | 22,90 | 61,09 | **39,2%** |

Cálculo detalhado do cenário A: II = 0,20 × 125,80 = 25,16; ICMS = 150,96/0,83 − 150,96 = 30,91; landed = 100,80+25,00+25,16+30,91 = 181,87; taxa = 0,14 × 299 = 41,86; net = 299 − 181,87 − 41,86 − 22,90 = 52,37; margem = 52,37/181,87 = 28,8%.
Cenário B: II = 0,60×125,80 − (20×5,60/5) = 75,48 − 22,40 = 53,08; base ICMS = 178,88; ICMS = 178,88/0,83 − 178,88 = 36,63; landed = 215,51.
Cenário C: II = 0,60×112,70 − (112/10) = 67,62 − 11,20 = 56,42; base = 169,12; ICMS = 34,64; landed = 203,76.
Cenário D: II = 0,60×87,90 − 11,20 = 41,54; base = 129,44; ICMS = 26,51; landed = 155,95.

Conclusões codificadas como regras de oportunidade do grupo (`OpportunityRules.HotElectronics`): (1) **cubagem decide** — sem dimensões, marcar `confidence_penalty=0,15` no `opportunity_score`; (2) faixa de II muda a margem em ~20 p.p. — `OrderService` recalcula com a quantidade pedida (já faz em §4.1 "Recalcula margem"), e o grid mostra margem para `qty=1` e para `qty=MOQ`; (3) margem mínima para exibir oportunidade do grupo = 20% (`MatchingOptions.MinMarginPctByGroup`).

### 6. UI e avisos

Grid de oportunidades: filtro de grupo já existe; adicionar chips de atributos do drone (modelo, baterias, câmera) na coluna de título, `MudTooltip` "Peso cubado desconhecido" e aviso Anatel/ANAC (`MudAlert` informativo no detalhe quando `requiresAnacNote`). Nenhuma mudança de fluxo de compra.

## Critérios de aceite (Given/When/Then)

1. **Given** título "Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift 2 Batteries", **When** normalizado, **Then** `attributes = {model:"E88 PRO", battery_count:"2", camera:"dual", video_res:"4k", foldable:true, fpv:true}` e os stopwords `hd`, `toys gift` removidos.
2. **Given** "Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável" (ML), **When** filtrado contra o item 1, **Then** passa no `AttributeRuleFilter` (perfil HotElectronics).
3. **Given** "Drone E88 Pro … 3 Baterias" vs. "… 2 Batteries", **When** filtrado, **Then** rejeitado por `battery_count` (crítico).
4. **Given** "E88 Pro 4K" vs. "E88 Pro 1080p", **When** filtrado, **Then** passa com penalidade soft de 0,10 e o LLM recebe `differences` sugeridas.
5. **Given** capinha "Galaxy S23 FE", **When** normalizada no grupo `mobile_acc`, **Then** `model` **não** é "S23" de drone (extrator não roda fora do grupo / sem palavra "drone").
6. **Given** cenários A–D da tabela, **When** `MarginCalculator.Compute`, **Then** `landed`, `net` e `margem %` batem com tolerância de R$ 0,02 / 0,1 p.p.
7. **Given** dimensões nulas, **When** calculado para Rakumart, **Then** usa peso real e `MarginResult.VolumetricUnknown = true`.
8. **Given** `MinMarginPctByGroup.hot_electronics = 20`, **When** cenário B (8,7%) é avaliado, **Then** a oportunidade é gravada mas não aparece no grid por padrão (filtro "abaixo do mínimo" desligado).
9. **Given** seed executado duas vezes, **When** consultado `category`, **Then** 6 linhas do grupo, sem duplicatas.

## Testes

- `tests/ChinaMarket.UnitTests/Matching/DroneExtractorsTests.cs` (`Category=Matching`): 25 títulos reais (Rakumart/Ali/ML/Shopee) em `Fixtures/titles.hot_electronics.json` com atributos esperados.
- `tests/ChinaMarket.UnitTests/Matching/AttributeRuleFilterHotElectronicsTests.cs`: casos 2–5 + kit, variante, preço fora da banda.
- `tests/ChinaMarket.UnitTests/Pricing/MarginCalculatorGroup2Tests.cs`: cenários A–D parametrizados (`[Theory]`), `ChargeableWeightKg` (real > cubado, cubado > real, nulos), dedução de US$ 20 não negativa.
- `tests/ChinaMarket.UnitTests/Data/CategorySeederTests.cs`: idempotência (Testcontainers PostgreSQL).
- `[Trait("Category","Live")]` `JudgeHotElectronicsLiveTests`: os 10 few-shots passam com o LLM real (`OPENAI_API_KEY`), precisão ≥ 9/10.
- Scraper: fixtures novas `Fixtures/{site}/drone-e88.html|json` para os 4 parsers, verificando `weight_kg` e dimensões (Rakumart).

## Definition of Done (checklist)

- [ ] Seed de 6 categorias `hot_electronics` + `scrape_job` (desabilitados) + migration
- [ ] Extratores `DroneModel`, `BatteryCount`, `CameraConfig`, `VideoResolution`, `FlightTime`, `Foldable`, `Fpv`, `Gps` registrados por grupo; sinônimos/stopwords do grupo em `Resources/`
- [ ] `RuleProfile.HotElectronics` no `AttributeRuleFilter`; few-shots `hot_electronics.json` (10)
- [ ] `tax_rule`/`fee_rule` do grupo versionadas; `MarginCalculator` com cubagem, faixa de II com dedução, frete de saída por peso; colunas de dimensões em `supplier_product` e parsers preenchendo quando disponível
- [ ] `MatchingOptions.MinMarginPctByGroup` e penalidade por cubagem desconhecida no `opportunity_score`
- [ ] Grid/detalhe com chips de atributos, tooltip de cubagem e aviso Anatel/ANAC
- [ ] Testes listados verdes (cenários A–D exatos); Live ≥ 9/10
- [ ] Grupo 2 ativado em produção após smoke (06-03) dos 4 sites com keyword "drone e88 pro"

## Riscos e observações

- **Cubagem é o fator dominante** (cenário C vs. D): drones têm caixas grandes; exigir dimensões no Rakumart (site informa) e pedir ao agente consolidar sem caixa de varejo quando possível — nota operacional no runbook.
- **Faixa de II por remessa** depende da consolidação (Rakumart agrupa vários SKUs em uma remessa): o `MarginCalculator` recebe `Qty` do pedido, mas a remessa real pode ser maior; `OrderService` exibe aviso "remessa consolidada pode mudar o II" e 06-09 documenta o processo.
- **"4K" é marketing** em todos esses drones (sensor 1080p ou menos); por isso `video_res` é soft. Mas anunciar "4K" no ML é responsabilidade do revendedor — aviso informativo.
- **Falsos positivos de modelo**: "E88" aparece em capas de bateria/peças ("hélice E88"); a guarda `drone|quadcopter` e o filtro de preço (peça custa < 20% do drone) resolvem; acrescentar stopword-guard `hélice|propeller|peça|spare` → `is_accessory=true` e rejeitar match drone↔acessório.
- **Volume de keywords dobra** o uso de proxies/LLM; revisar orçamento em 06-08 antes de habilitar os `scrape_job`.

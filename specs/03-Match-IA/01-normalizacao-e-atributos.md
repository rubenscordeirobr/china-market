# 01 — Normalização de Títulos e Extração de Atributos

| Campo | Valor |
|---|---|
| Fase | 03 — Match IA |
| Agente | matching-ai |
| Depende de | 00-01 (solução .NET), 00-03 (entidades/AppDbContext), 01-02 (supplier_product populado), 02-01 (marketplace_listing populado) |
| Estimativa | 2d |
| Status | todo |

## Objetivo

Implementar o **Estágio 1** do funil de match (§3.2): um `ITitleNormalizer` em C# puro (custo zero, sem rede) que transforma um `title_raw` de fornecedor (EN/ZH traduzido) ou de marketplace (PT-BR) em um `NormalizedTitle` com texto limpo, tokens canônicos e atributos estruturados. A saída alimenta o `attributes JSONB`, o embedding (03-02), o gerador de queries (03-03) e o filtro determinístico (03-04).

## Contexto

§3.1: títulos de fornecedor são longos e repletos de keywords ("*Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift*"); títulos do ML são curtos e variáveis ("*Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável*"). §3.2 Estágio 1 exige: lowercase, remoção de acentos/emoji, remoção de stopwords de marketing, extração por regex de **modelo, capacidade, compatibilidade, quantidade, tecnologia**, e dicionário de sinônimos PT/EN/ZH (`capinha ↔ case ↔ 手机壳`). Regras do agente: recursos em `Resources/*.json` carregados uma vez via `IOptions`.

## Escopo

**Dentro**
- `ITitleNormalizer` + `TitleNormalizer` em `src/ChinaMarket.Matching/Normalization/`.
- `AttributeExtractor` com regex compiladas (`GeneratedRegex`).
- `Resources/stopwords.pt.json`, `Resources/stopwords.en.json`, `Resources/synonyms.json` (Embedded Resource).
- `NormalizedTitle` e `ProductAttributes` records; serialização para `attributes JSONB`.
- Registro DI `AddTitleNormalization()`.
- Tabela de 20 títulos reais → saída esperada como teste parametrizado.

**Fora**
- Embeddings, busca vetorial (03-02); geração de queries (03-03); persistência em lote dos atributos (feita pelo backfill de 03-02 e pelo pipeline 03-06).
- Tradução automática ZH→PT (apenas sinônimos de dicionário).

## Tarefas

### 1. Records de saída — `src/ChinaMarket.Matching/Normalization/NormalizedTitle.cs`

```csharp
namespace ChinaMarket.Matching.Normalization;

public sealed record ProductAttributes(
    string? ProductType,          // "capinha", "pelicula", "fone", "drone", "powerbank", "carregador", "cabo"
    string? Brand,                // "apple", "samsung", "xiaomi", "jbl", "baseus"
    string? Model,                // "e88", "e99", "k3", "a54", "f9"
    int? CapacityMah,             // 10000
    IReadOnlyList<string> Compatibility,  // ["iphone 15 pro max", "galaxy a54"]
    int? Quantity,                // kit 3 → 3; "2 baterias" → 2 (ver QuantityKind)
    string? QuantityKind,         // "kit" | "baterias" | "pecas" | null
    IReadOnlyList<string> Tech,   // ["4k", "tws", "bt5.3", "type-c", "wifi", "fpv"]
    string? Color)
{
    public static readonly ProductAttributes Empty = new(null, null, null, null, [], null, null, [], null);
}

public sealed record NormalizedTitle(
    string Raw,
    string Text,                         // texto limpo, sem stopwords, sinônimos canonizados
    IReadOnlyList<string> Tokens,        // tokens únicos em ordem de aparição
    ProductAttributes Attributes)
{
    public string AttributesJson => System.Text.Json.JsonSerializer.Serialize(Attributes, JsonOpts.Default);
}
```

`JsonOpts.Default`: `PropertyNamingPolicy = SnakeCaseLower`, `DefaultIgnoreCondition = WhenWritingNull`.

### 2. Interface — `src/ChinaMarket.Matching/Normalization/ITitleNormalizer.cs`

```csharp
public interface ITitleNormalizer
{
    NormalizedTitle Normalize(string titleRaw);
}
```

### 3. Recursos — `src/ChinaMarket.Matching/Resources/`

Marcar os três arquivos como `<EmbeddedResource Include="Resources\*.json" />` no `.csproj`.

`stopwords.pt.json` (trecho; completar com ≥ 60 entradas):
```json
["frete gratis","frete grátis","promocao","promoção","oferta","original","lancamento","lançamento","novo","nova",
 "top","premium","envio imediato","pronta entrega","12x","sem juros","barato","qualidade","melhor","super",
 "2023","2024","2025","2026","com nota fiscal","nf","garantia","brinde","imperdivel","exclusivo","luxo","lindo"]
```

`stopwords.en.json` (≥ 60 entradas):
```json
["hot sale","free shipping","new","original","high quality","wholesale","dropshipping","gift","toys","for",
 "with","and","the","2023","2024","2025","2026","luxury","fashion","portable","mini","pro quality","best",
 "cheap","hot","arrival","style","universal","accessories","1pcs","lot"]
```

> `1pcs`/`lot` são removidos do texto **depois** da extração de quantidade (a extração roda sobre o texto cru lowercase).

`synonyms.json` — mapa *termo → canônico*; o canônico é sempre PT-BR singular:
```json
{
  "capinha": ["capinha","capa","case","capa de celular","phone case","cover","手机壳","保护套","silicone case","capa anti impacto"],
  "pelicula": ["pelicula","película","screen protector","tempered glass","vidro temperado","pelicula 3d","pelicula de vidro","钢化膜","保护膜"],
  "fone": ["fone","fone de ouvido","fones","earphone","earphones","earbuds","headset","headphone","headphones","耳机","蓝牙耳机","auricular"],
  "drone": ["drone","quadcopter","rc quadcopter","uav","无人机","mini drone"],
  "powerbank": ["powerbank","power bank","carregador portatil","carregador portátil","bateria externa","充电宝","移动电源"],
  "carregador": ["carregador","charger","fonte","adapter","adaptador de tomada","充电器","fast charger"],
  "cabo": ["cabo","cable","cabo usb","data cable","数据线","cord"],
  "smartwatch": ["smartwatch","relogio inteligente","relógio inteligente","smart watch","智能手表"],
  "caixa de som": ["caixa de som","speaker","bluetooth speaker","alto-falante","蓝牙音箱"],
  "suporte": ["suporte","holder","stand","mount","支架","suporte veicular","car holder"],
  "camera dupla": ["camera dupla","câmera dupla","dual camera","dual cam","双摄像头"],
  "dobravel": ["dobravel","dobrável","foldable","folding","可折叠"],
  "sem fio": ["sem fio","wireless","无线"],
  "bateria": ["bateria","baterias","battery","batteries","电池"]
}
```

### 4. Carregamento — `src/ChinaMarket.Matching/Normalization/NormalizationResources.cs`

```csharp
public sealed class NormalizationResources
{
    public required FrozenSet<string> Stopwords { get; init; }                  // pt + en, já normalizadas
    public required FrozenDictionary<string, string> Synonyms { get; init; }    // termo normalizado → canônico
    public required IReadOnlyList<string> SynonymsLongestFirst { get; init; }   // para substituição de frases

    public static NormalizationResources LoadEmbedded()
    {
        var asm = typeof(NormalizationResources).Assembly;
        string Read(string name)
        {
            using var s = asm.GetManifestResourceStream($"ChinaMarket.Matching.Resources.{name}")
                ?? throw new InvalidOperationException($"Recurso {name} não embutido.");
            using var r = new StreamReader(s); return r.ReadToEnd();
        }
        var sw = JsonSerializer.Deserialize<string[]>(Read("stopwords.pt.json"))!
            .Concat(JsonSerializer.Deserialize<string[]>(Read("stopwords.en.json"))!)
            .Select(TextCleaner.Basic).ToFrozenSet();
        var raw = JsonSerializer.Deserialize<Dictionary<string, string[]>>(Read("synonyms.json"))!;
        var map = new Dictionary<string, string>();
        foreach (var (canon, terms) in raw)
            foreach (var t in terms) map[TextCleaner.Basic(t)] = canon;
        return new()
        {
            Stopwords = sw,
            Synonyms = map.ToFrozenDictionary(),
            SynonymsLongestFirst = map.Keys.OrderByDescending(k => k.Length).ToList()
        };
    }
}
```

Registrar como singleton: `services.AddSingleton(NormalizationResources.LoadEmbedded());`.

### 5. Limpeza básica — `TextCleaner.cs`

```csharp
public static partial class TextCleaner
{
    [GeneratedRegex(@"[\p{So}\p{Cs}\p{Cn}]|[☀-➿]|[️‍]")] private static partial Regex Emoji();
    [GeneratedRegex(@"[^\p{L}\p{Nd}\s\.\-\+/]")] private static partial Regex Punct();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

    /// lowercase + sem acentos + sem emoji + pontuação irrelevante removida + espaços colapsados
    public static string Basic(string s)
    {
        var lower = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        var t = sb.ToString().Normalize(NormalizationForm.FormC);
        t = Emoji().Replace(t, " ");
        t = Punct().Replace(t, " ");
        return Spaces().Replace(t, " ").Trim();
    }
}
```

Caracteres CJK (`\p{L}`) são preservados para o dicionário de sinônimos.

### 6. Extrator de atributos — `AttributeExtractor.cs`

```csharp
public sealed partial class AttributeExtractor
{
    // modelo: letra(s)+dígitos ou dígitos+letras, 2–6 chars, opcionalmente "pro|max|plus|mini|lite|ultra"
    [GeneratedRegex(@"\b(?<m>(?:[a-z]{1,3}\d{1,4}[a-z]?|\d{1,2}[a-z]{1,2}\d{0,2}))(?:\s?(?<suf>pro max|pro|max|plus|mini|lite|ultra|s))?\b")]
    private static partial Regex ModelRx();
    [GeneratedRegex(@"\b(?<n>\d{1,3}[\.,]?\d{3}|\d{3,6})\s?mah\b")] private static partial Regex MahRx();
    [GeneratedRegex(@"\b(?:iphone|ip)\s?(?<g>\d{1,2}|x[rs]?|se)(?:\s?(?<v>pro max|pro|plus|mini))?\b")] private static partial Regex IphoneRx();
    [GeneratedRegex(@"\b(?:galaxy|samsung)\s?(?<v>[asmzj]\d{1,2}[a-z]?(?:\s?(?:fe|ultra|plus|\+))?|note\s?\d{1,2}|s\d{2}(?:\s?(?:ultra|plus|fe))?)\b")] private static partial Regex GalaxyRx();
    [GeneratedRegex(@"\b(?:moto|motorola)\s?(?<v>[ge]\d{1,2}(?:\s?(?:power|plus|play))?|edge\s?\d{2})\b")] private static partial Regex MotoRx();
    [GeneratedRegex(@"\b(?:redmi|xiaomi|poco)\s?(?<v>(?:note\s?)?\d{1,2}[a-z]?(?:\s?(?:pro|plus))?|[xmfc]\d{1,2}(?:\s?pro)?)\b")] private static partial Regex XiaomiRx();
    [GeneratedRegex(@"\b(?:kit|conjunto|set|pack)\s?(?:com\s|de\s|c/\s?)?(?<n>\d{1,2})\b|\b(?<n2>\d{1,2})\s?(?:pcs|pecas|peças|unidades|un|x)\b")] private static partial Regex KitRx();
    [GeneratedRegex(@"\b(?<n>\d)\s?(?:baterias?|batteries|battery)\b|\b(?:com|with)\s(?<n2>\d)\s?(?:bat)")] private static partial Regex BatteriesRx();
    [GeneratedRegex(@"\b(?<t>4k|8k|1080p|720p|hd|full hd|tws|anc|fpv|wifi|gps|nfc|ipx\d|ip6[78]|pd|qc\s?3\.0|magsafe|led|oled)\b|\b(?:bluetooth|bt)\s?v?(?<bt>5\.\d|4\.\d)\b|\b(?<tc>type[\s\-]?c|usb[\s\-]?c|lightning|micro[\s\-]?usb)\b|\b(?<w>\d{2,3})\s?w\b")]
    private static partial Regex TechRx();
    [GeneratedRegex(@"\b(preto|preta|branco|branca|azul|vermelho|rosa|verde|roxo|transparente|black|white|blue|red|pink|green|purple|clear|transparent)\b")] private static partial Regex ColorRx();

    private static readonly string[] Brands = ["apple","samsung","xiaomi","redmi","poco","motorola","jbl","baseus","anker","lenovo","qcy","haylou","ugreen","kaiqisj","dji","awei","lehmox"];
    private static readonly string[] Types = ["capinha","pelicula","fone","drone","powerbank","carregador","cabo","smartwatch","caixa de som","suporte"];

    public ProductAttributes Extract(string cleanText, string canonText)
    {
        var compat = new List<string>();
        foreach (Match m in IphoneRx().Matches(cleanText))
            compat.Add($"iphone {m.Groups["g"].Value}{(m.Groups["v"].Success ? " " + m.Groups["v"].Value : "")}".Trim());
        foreach (Match m in GalaxyRx().Matches(cleanText)) compat.Add($"galaxy {Compact(m.Groups["v"].Value)}");
        foreach (Match m in MotoRx().Matches(cleanText)) compat.Add($"moto {Compact(m.Groups["v"].Value)}");
        foreach (Match m in XiaomiRx().Matches(cleanText)) compat.Add($"xiaomi {Compact(m.Groups["v"].Value)}");

        // modelo: ignora tokens que já são compatibilidade ou tecnologia (ex.: "a54" dentro de "galaxy a54", "5.3")
        string? model = null;
        foreach (Match m in ModelRx().Matches(cleanText))
        {
            var tok = m.Groups["m"].Value;
            if (compat.Any(c => c.EndsWith(tok))) continue;
            if (tok is "4k" or "8k" or "hd" or "5g" or "4g" or "3d" or "1s") continue;
            model = m.Groups["suf"].Success ? $"{tok} {m.Groups["suf"].Value}" : tok;
            break;
        }

        int? mah = MahRx().Match(cleanText) is { Success: true } mm
            ? int.Parse(mm.Groups["n"].Value.Replace(".", "").Replace(",", "")) : null;

        int? qty = null; string? qtyKind = null;
        if (BatteriesRx().Match(cleanText) is { Success: true } b)
        { qty = int.Parse(b.Groups["n"].Success ? b.Groups["n"].Value : b.Groups["n2"].Value); qtyKind = "baterias"; }
        else if (KitRx().Match(cleanText) is { Success: true } k)
        { qty = int.Parse(k.Groups["n"].Success ? k.Groups["n"].Value : k.Groups["n2"].Value); qtyKind = "kit"; }

        var tech = new SortedSet<string>();
        foreach (Match m in TechRx().Matches(cleanText))
        {
            if (m.Groups["t"].Success) tech.Add(m.Groups["t"].Value.Replace(" ", ""));
            if (m.Groups["bt"].Success) tech.Add("bt" + m.Groups["bt"].Value);
            if (m.Groups["tc"].Success) tech.Add(Regex.Replace(m.Groups["tc"].Value, @"[\s\-]", "-").Replace("usb-c", "type-c"));
            if (m.Groups["w"].Success) tech.Add(m.Groups["w"].Value + "w");
        }

        var brand = Brands.FirstOrDefault(br => Regex.IsMatch(cleanText, $@"\b{br}\b"));
        var type = Types.FirstOrDefault(t => Regex.IsMatch(canonText, $@"\b{t}\b"));
        var color = ColorRx().Match(canonText) is { Success: true } c ? CanonColor(c.Value) : null;

        return new(type, brand, model, mah, compat.Distinct().ToList(), qty, qtyKind, tech.ToList(), color);
    }

    private static string Compact(string v) => Regex.Replace(v, @"\s+", " ").Replace(" +", "+").Trim();
    private static string CanonColor(string c) => c switch
    {
        "black" or "preta" => "preto", "white" or "branca" => "branco", "blue" => "azul", "red" => "vermelho",
        "pink" => "rosa", "green" => "verde", "purple" => "roxo", "clear" or "transparent" => "transparente", _ => c
    };
}
```

### 7. Normalizador — `TitleNormalizer.cs`

```csharp
public sealed class TitleNormalizer(NormalizationResources res, AttributeExtractor extractor) : ITitleNormalizer
{
    public NormalizedTitle Normalize(string titleRaw)
    {
        var clean = TextCleaner.Basic(titleRaw);                  // 1. lower/acentos/emoji
        var canon = ApplySynonyms(clean);                          // 2. frases → canônico (longest-first)
        var attrs = extractor.Extract(clean, canon);               // 3. atributos sobre texto cru e canônico
        var tokens = canon.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 1 && !res.Stopwords.Contains(t))
            .Distinct().ToList();
        var text = RemoveStopwordPhrases(string.Join(' ', tokens));
        return new(titleRaw, text, text.Split(' ', StringSplitOptions.RemoveEmptyEntries), attrs);
    }

    private string ApplySynonyms(string s)
    {
        foreach (var term in res.SynonymsLongestFirst)
            s = Regex.Replace(s, $@"(?<![\p{{L}}\p{{Nd}}]){Regex.Escape(term)}(?![\p{{L}}\p{{Nd}}])", res.Synonyms[term]);
        return s;
    }

    private string RemoveStopwordPhrases(string s)
    {
        foreach (var sw in res.Stopwords.Where(w => w.Contains(' ')))
            s = s.Replace(sw, " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
```

### 8. DI — `src/ChinaMarket.Matching/DependencyInjection.cs`

```csharp
public static IServiceCollection AddTitleNormalization(this IServiceCollection s) => s
    .AddSingleton(NormalizationResources.LoadEmbedded())
    .AddSingleton<AttributeExtractor>()
    .AddSingleton<ITitleNormalizer, TitleNormalizer>();
```

### 9. Persistência de atributos

Ao salvar `supplier_product`/`marketplace_listing`, workers (01-xx, 02-xx) já gravam `title_normalized`. Nesta fase, `EmbeddingBackfillJob` (03-02) passa a gravar também `attributes = norm.AttributesJson` e `title_normalized = norm.Text` para todo registro com `attributes = '{}'`.

## Critérios de aceite

- **Given** `"Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift 🔥"` **When** `Normalize` **Then** `Text == "drone e88 pro 4k hd camera dupla wifi fpv dobravel"`, `Model == "e88 pro"`, `Tech ⊇ {4k, hd, wifi, fpv}`, `ProductType == "drone"`, sem emoji.
- **Given** `"Capinha Silicone Aveludada iPhone 15 Pro Max Frete Grátis"` **When** `Normalize` **Then** `ProductType == "capinha"`, `Compatibility == ["iphone 15 pro max"]`, `Model == null`, texto sem "frete gratis".
- **Given** `"Kit 3 Película 3D Vidro Galaxy A54 5G"` **Then** `Quantity == 3`, `QuantityKind == "kit"`, `Compatibility == ["galaxy a54"]`, `ProductType == "pelicula"`.
- **Given** `"Power Bank 10.000mAh Type-C 22.5W Original"` **Then** `CapacityMah == 10000`, `Tech ⊇ {type-c, 22w}` (potência arredondada para inteiro é aceitável: documentar), `ProductType == "powerbank"`.
- **Given** `"蓝牙耳机 TWS 5.3 Fone Bluetooth"` **Then** `ProductType == "fone"`, `Tech ⊇ {tws, bt5.3}`.
- **Given** título vazio ou só emojis **Then** retorna `NormalizedTitle` com `Text == ""` e `Attributes.Empty`, sem exceção.
- `Normalize` é determinístico e thread-safe (singleton); 10.000 títulos normalizados em < 1 s em máquina de dev.

## Testes

`tests/ChinaMarket.UnitTests/Matching/TitleNormalizerTests.cs` — `[Trait("Category","Matching")]`, `[Theory]` com `MemberData` da tabela abaixo (campos vazios = `null`):

| # | Título real | type | model | mAh | compat | qty/kind | tech |
|---|---|---|---|---|---|---|---|
| 1 | Drone E88 Pro 4K HD Dual Camera WiFi FPV Foldable RC Quadcopter Toys Gift | drone | e88 pro | | | | 4k,fpv,hd,wifi |
| 2 | Drone E88 Pro Câmera Dupla 4k Com 2 Baterias Dobrável | drone | e88 pro | | | 2/baterias | 4k |
| 3 | Mini Drone E99 Pro2 Wifi Fpv Câmera Hd Dobrável 3 Baterias | drone | e99 pro | | | 3/baterias | fpv,hd,wifi |
| 4 | Drone K3 Dobrável Câmera 1080p Hd Wifi Controle Remoto | drone | k3 | | | | 1080p,hd,wifi |
| 5 | Capinha Silicone Aveludada iPhone 15 Pro Max Frete Grátis | capinha | | | iphone 15 pro max | | |
| 6 | Case For iPhone 15 Pro Max Liquid Silicone Soft Cover Shockproof | capinha | | | iphone 15 pro max | | |
| 7 | Capa Anti Impacto Transparente Samsung Galaxy A54 5G | capinha | | | galaxy a54 | | |
| 8 | Kit 3 Película 3D Vidro Galaxy A54 5G | pelicula | | | galaxy a54 | 3/kit | |
| 9 | Tempered Glass Screen Protector For Samsung Galaxy A54 9H Full Cover 2pcs | pelicula | | | galaxy a54 | 2/kit | |
| 10 | Película Privacidade iPhone 13 Vidro Temperado | pelicula | | | iphone 13 | | |
| 11 | Fone De Ouvido Bluetooth 5.3 Tws Sem Fio F9 Original | fone | f9 | | | | bt5.3,tws |
| 12 | TWS F9-5 Wireless Earphones Bluetooth 5.3 LED Display Power Bank 2000mAh Headset | fone | f9 | 2000 | | | bt5.3,led,tws |
| 13 | Fone Bluetooth Lenovo LP40 Pro TWS Preto | fone | lp40 pro | | | | tws |
| 14 | Lenovo LP40 Pro TWS Earbuds Bluetooth 5.1 Noise Reduction | fone | lp40 pro | | | | bt5.1,tws |
| 15 | Carregador Portátil Power Bank 10.000mAh Type-C Original | powerbank | | 10000 | | | type-c |
| 16 | Power Bank 20000mAh Fast Charging PD 22.5W Portable Charger Dual USB | powerbank | | 20000 | | | pd,22w |
| 17 | Cabo Usb Tipo C Turbo 3a 1 Metro Carregamento Rápido | cabo | | | | | type-c |
| 18 | Smartwatch D20 Y68 Relógio Inteligente Bluetooth Rosa | smartwatch | d20 | | | | |
| 19 | Caixa De Som Bluetooth Jbl Go 3 Original Portátil | caixa de som | go 3? → `go3` não casa; esperado `null` | | | | |
| 20 | Suporte Veicular Celular Magnético Magsafe Carro | suporte | | | | | magsafe |

> Linha 19 documenta uma limitação conhecida do regex de modelo (`go 3`); registrar como `[Fact(Skip)]` com issue para ampliar o padrão na iteração 2. Linha 17: "tipo c" deve entrar em `synonyms.json` → `type-c` ou no `TechRx`; o teste força a decisão (acrescentar `"type-c": ["tipo c","tipo-c","usb c"]`).

Testes adicionais: `TextCleanerTests` (acentos, emoji ZWJ, CJK preservado), `NormalizationResourcesTests` (carrega embutidos, sem duplicidade de termos apontando para canônicos diferentes), benchmark simples com `Stopwatch` (< 100 µs/título).

## Definition of Done

- [ ] `dotnet build src/ChinaMarket.Matching` sem warnings (`TreatWarningsAsErrors`).
- [ ] `dotnet test tests/ChinaMarket.UnitTests --filter Category=Matching` verde, 20 casos da tabela cobertos (19 passando + 1 skip documentado).
- [ ] Recursos JSON embutidos, carregados uma única vez (singleton) e validados em teste.
- [ ] `AddTitleNormalization()` registrado em `ChinaMarket.Web/Program.cs` e em `Worker.Marketplace/Program.cs`.
- [ ] Nenhuma dependência de rede ou de banco no namespace `Normalization`.
- [ ] Revisão do `qa-reviewer` concluída.

## Riscos e observações

- **Regex de modelo é ambígua** (`a54` pode ser compat ou modelo; `5g` é rede, não modelo). Mitigação: lista de exclusão + prioridade compat > modelo; o filtro determinístico (03-04) só usa `Model` quando **ambos** os lados o têm.
- **Sinônimos crescem com o catálogo**: manter `synonyms.json` no repositório (versionado) nesta fase; migrar para tabela `synonym` + cache só se a equipe de operação precisar editar sem deploy (fora de escopo).
- **Títulos em chinês puro** passam pelo dicionário mas o texto residual fica com ideogramas; o embedding multilíngue (03-02) compensa.
- **Potência com decimal** (`22.5w`) é capturada como `22w`; suficiente para o filtro (não é atributo crítico).

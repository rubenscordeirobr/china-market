using System.Collections.Concurrent;
using System.Text.Json;

namespace ChinaMarket.Scraping.Core.Selectors;

/// <summary>
/// Carrega e valida os <c>Selectors/*.selectors.json</c> versionados — nenhum seletor vive em C#
/// (§5.3/§9). Os specs 02-02/02-03 referem-se a esta classe como <c>SelectorsProvider</c>;
/// o nome canônico é <c>SelectorRegistry</c>.
/// </summary>
public sealed class SelectorRegistry
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly ConcurrentDictionary<string, SelectorSet> _sets = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lê todos os <c>*.selectors.json</c> de <paramref name="directory"/>
    /// (default no DI: <c>Path.Combine(AppContext.BaseDirectory, "Selectors")</c>) e valida cada um.
    /// </summary>
    /// <exception cref="InvalidDataException">Arquivo malformado ou seletor inválido (<c>site.page.key</c>).</exception>
    public SelectorRegistry(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.selectors.json"))
        {
            SelectorSet? set;
            try
            {
                set = JsonSerializer.Deserialize<SelectorSet>(File.ReadAllText(file), Json);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"JSON de seletores malformado: {file}", ex);
            }

            var validated = Validate(set, file);
            _sets[validated.Site] = validated;
        }
    }

    /// <summary>Conjunto de seletores de um site; lança <see cref="KeyNotFoundException"/> se ausente.</summary>
    public SelectorSet Get(string site) =>
        _sets.TryGetValue(site, out var s) ? s : throw new KeyNotFoundException($"Sem seletores para '{site}'");

    /// <summary>Sites carregados.</summary>
    public IReadOnlyCollection<string> Sites => _sets.Keys.ToArray();

    private static SelectorSet Validate(SelectorSet? set, string file)
    {
        if (set is null || string.IsNullOrWhiteSpace(set.Site))
            throw new InvalidDataException($"Arquivo de seletores sem 'site': {file}");
        if (string.IsNullOrWhiteSpace(set.Version) || string.IsNullOrWhiteSpace(set.BaseUrl))
            throw new InvalidDataException($"{set.Site}: 'version' e 'baseUrl' são obrigatórios ({file})");
        if (set.Pages is null || set.Pages.Count == 0)
            throw new InvalidDataException($"{set.Site}: nenhuma página definida ({file})");

        foreach (var (pageKey, page) in set.Pages)
        {
            if (string.IsNullOrWhiteSpace(page.Url))
                throw new InvalidDataException($"{set.Site}.{pageKey}: 'url' é obrigatória ({file})");
            if (pageKey.Equals("search", StringComparison.OrdinalIgnoreCase)
                && !page.Url.Contains("{keyword}", StringComparison.Ordinal)
                && !page.Url.Contains("{keywordSlug}", StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"{set.Site}.{pageKey}: a url da página search deve conter {{keyword}} ou {{keywordSlug}} ({file})");
            if (page.Selectors is null)
                throw new InvalidDataException($"{set.Site}.{pageKey}: 'selectors' é obrigatório ({file})");

            foreach (var (key, def) in page.Selectors)
            {
                var valid = !string.IsNullOrWhiteSpace(def.Css)
                    || (!string.IsNullOrWhiteSpace(def.Role) && !string.IsNullOrWhiteSpace(def.Name))
                    || !string.IsNullOrWhiteSpace(def.Text);
                if (!valid)
                    throw new InvalidDataException(
                        $"Seletor inválido em {set.Site}.{pageKey}.{key}: precisa de css OU (role+name) OU text ({file})");
            }
        }

        return set;
    }
}

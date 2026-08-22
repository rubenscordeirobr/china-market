using System.Globalization;
using System.Text.Json.Nodes;

namespace ChinaMarket.Scraping.Core.Parsing;

/// <summary>
/// Navegação mínima de JSON path para os <c>intercept.jsonPath</c> dos seletores
/// (ex.: <c>$.data.result</c>, <c>$.data.items[0].list</c>). Não é um JSONPath completo:
/// apenas propriedades e índices numéricos — suficiente para as respostas XHR interceptadas.
/// </summary>
public static class JsonPathLite
{
    /// <summary>Resolve <paramref name="path"/> a partir de <paramref name="root"/>; <c>null</c> se algum passo faltar.</summary>
    public static JsonNode? Select(JsonNode? root, string? path)
    {
        if (root is null || string.IsNullOrWhiteSpace(path))
            return root;

        var current = root;
        var trimmed = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..]
            : path.StartsWith('$') ? path[1..]
            : path;

        foreach (var segment in trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = segment;
            var indexes = new List<int>();
            var bracket = name.IndexOf('[', StringComparison.Ordinal);
            if (bracket >= 0)
            {
                foreach (var part in name[bracket..].Split('[', StringSplitOptions.RemoveEmptyEntries))
                {
                    var digits = part.TrimEnd(']');
                    if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
                        indexes.Add(idx);
                    else
                        return null;
                }

                name = name[..bracket];
            }

            if (name.Length > 0)
            {
                current = current is JsonObject obj && obj.TryGetPropertyValue(name, out var next) ? next : null;
                if (current is null)
                    return null;
            }

            foreach (var idx in indexes)
            {
                current = current is JsonArray arr && idx < arr.Count ? arr[idx] : null;
                if (current is null)
                    return null;
            }
        }

        return current;
    }
}

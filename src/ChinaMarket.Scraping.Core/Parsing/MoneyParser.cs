using System.Globalization;
using System.Text.RegularExpressions;

namespace ChinaMarket.Scraping.Core.Parsing;

/// <summary>
/// Helpers culturais de parse compartilhados pelos scrapers (01-03 Rakumart, 01-04 AliExpress):
/// preços exibidos em pt-BR ("R$ 1.234,56"), CNY ("¥ 12,50") ou formato neutro ("12.5"),
/// pesos ("0,25 kg" / "250 g") e inteiros com separador de milhar ("1.234 vendidos").
/// </summary>
public static partial class MoneyParser
{
    /// <summary>
    /// Extrai um valor monetário de um texto livre. Regras: com ',' e '.', o separador que aparece
    /// por último é o decimal (pt-BR "1.234,56" → 1234.56; en "1,234.56" → 1234.56); apenas ','
    /// → vírgula decimal ("12,50" → 12.50); apenas '.' → ponto decimal ("12.5" → 12.5).
    /// Devolve <c>null</c> quando não há dígitos.
    /// </summary>
    public static decimal? ParseMoney(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = MoneyRegex().Match(text);
        if (!m.Success)
            return null;

        var raw = m.Value;
        var lastComma = raw.LastIndexOf(',');
        var lastDot = raw.LastIndexOf('.');

        string normalized;
        if (lastComma >= 0 && lastDot >= 0)
        {
            // O separador mais à direita é o decimal; o outro é milhar.
            normalized = lastComma > lastDot
                ? raw.Replace(".", string.Empty, StringComparison.Ordinal).Replace(',', '.')
                : raw.Replace(",", string.Empty, StringComparison.Ordinal);
        }
        else if (lastComma >= 0)
        {
            normalized = raw.Replace(',', '.');
        }
        else
        {
            normalized = raw;
        }

        return decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>
    /// Extrai um peso em kg de textos como "Peso: 0,25 kg" ou "250 g" (g → /1000).
    /// Devolve <c>null</c> quando não há unidade reconhecível.
    /// </summary>
    public static decimal? ParseWeightKg(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = WeightRegex().Match(text);
        if (!m.Success)
            return null;

        var value = ParseMoney(m.Groups["num"].Value);
        if (value is null)
            return null;

        var isGrams = m.Groups["unit"].Value.Equals("g", StringComparison.OrdinalIgnoreCase);
        return decimal.Round(isGrams ? value.Value / 1000m : value.Value, 3);
    }

    /// <summary>
    /// Extrai o primeiro inteiro de um texto, tolerando separador de milhar
    /// ("1.234 vendidos" → 1234; "Pedido mínimo: 2 peças" → 2). <c>null</c> sem dígitos.
    /// </summary>
    public static int? ParseIntLoose(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var m = IntRegex().Match(text);
        if (!m.Success)
            return null;

        var digits = m.Value.Replace(".", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal);
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    [GeneratedRegex(@"-?\d+(?:[.,]\d{3})*(?:[.,]\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex MoneyRegex();

    [GeneratedRegex(@"(?<num>\d+(?:[.,]\d+)?)\s*(?<unit>kg|g)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WeightRegex();

    [GeneratedRegex(@"\d{1,3}(?:[.,]\d{3})+|\d+", RegexOptions.CultureInvariant)]
    private static partial Regex IntRegex();
}

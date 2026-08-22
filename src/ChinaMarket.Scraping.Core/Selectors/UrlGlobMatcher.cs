using System.Text.RegularExpressions;

namespace ChinaMarket.Scraping.Core.Selectors;

/// <summary>
/// Converte o <c>intercept.urlGlob</c> dos seletores (<c>**/fn/search-pc/index*</c>) em regex —
/// os padrões de URL vivem no JSON versionado, nunca em C#.
/// </summary>
public static class UrlGlobMatcher
{
    /// <summary>Regex equivalente ao glob (<c>**</c> = qualquer trecho, <c>*</c> = trecho sem <c>/</c>).</summary>
    public static Regex ToRegex(string glob) => new(
        "^" + Regex.Escape(glob)
            .Replace(@"\*\*", "§§", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
            .Replace("§§", ".*", StringComparison.Ordinal) + "$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));
}

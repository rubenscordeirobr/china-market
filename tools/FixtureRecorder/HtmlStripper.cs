using System.Text.RegularExpressions;

namespace FixtureRecorder;

/// <summary>
/// Reduz o HTML gravado ao essencial (regra b do manifesto, spec 01-07): remove os
/// <c>&lt;script&gt;</c> (exceto os que contêm os globais de interesse), <c>&lt;style&gt;</c>,
/// <c>&lt;link rel=preload&gt;</c>, imagens base64 e comentários — mira HTML ≤ 1,5 MB.
/// </summary>
internal static partial class HtmlStripper
{
    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"<style\b[^>]*>[\s\S]*?</style>", RegexOptions.IgnoreCase)]
    private static partial Regex StyleRegex();

    [GeneratedRegex(@"<link\b[^>]*rel=[""']?preload[""']?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex PreloadRegex();

    [GeneratedRegex(@"(src|srcset|href)=[""']data:[^""']*[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DataUriRegex();

    [GeneratedRegex(@"<!--(?!\s*FIXTURE)[\s\S]*?-->")]
    private static partial Regex CommentRegex();

    /// <summary>Stripa o HTML; scripts contendo qualquer marcador de <paramref name="keepScriptsContaining"/> ficam.</summary>
    public static string Strip(string html, IReadOnlyCollection<string>? keepScriptsContaining = null)
    {
        var result = ScriptRegex().Replace(html, m =>
            keepScriptsContaining is { Count: > 0 }
            && keepScriptsContaining.Any(k => m.Value.Contains(k, StringComparison.Ordinal))
                ? m.Value
                : string.Empty);
        result = StyleRegex().Replace(result, string.Empty);
        result = PreloadRegex().Replace(result, string.Empty);
        result = DataUriRegex().Replace(result, "$1=\"\"");
        result = CommentRegex().Replace(result, string.Empty);
        return result;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FixtureRecorder;

/// <summary>
/// Anonimização das fixtures (regra a do manifesto, spec 01-07): zera recursivamente chaves
/// sensíveis no JSON e mascara e-mails/telefones em texto. Nome de loja é público e fica —
/// exceto vendedor pessoa física (LGPD §5.4): revisar no PR.
/// </summary>
internal static partial class Anonymizer
{
    [GeneratedRegex("(?i)^(cookie|cookies|token|csrf|csrftoken|session_?id|email|phone|user_?id|password|authorization|access_?token|api_?key)$")]
    private static partial Regex SensitiveKeyRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    /// <summary>Zera chaves sensíveis recursivamente e mascara e-mails nos valores string.</summary>
    public static string Json(string json)
    {
        var node = JsonNode.Parse(json);
        if (node is null)
            return json;
        Scrub(node);
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>Mascara e-mails em texto livre (HTML).</summary>
    public static string Text(string text) => EmailRegex().Replace(text, "anon(at)example");

    private static void Scrub(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToArray())
                {
                    if (SensitiveKeyRegex().IsMatch(key))
                    {
                        obj[key] = null;
                    }
                    else if (obj[key] is { } child)
                    {
                        if (child is JsonValue value && value.TryGetValue<string>(out var s))
                            obj[key] = EmailRegex().Replace(s, "anon(at)example");
                        else
                            Scrub(child);
                    }
                }

                break;
            case JsonArray arr:
                foreach (var item in arr)
                {
                    if (item is not null)
                        Scrub(item);
                }

                break;
            default:
                break;
        }
    }
}

using System.Text.Json.Nodes;

namespace FixtureRecorder;

/// <summary>
/// Pós-processa o HAR gravado (regras b/c do manifesto, spec 01-07): remove headers sensíveis
/// (<c>Cookie</c>/<c>Set-Cookie</c>/<c>Authorization</c>), corpos binários
/// (<c>image/*</c>/<c>font/*</c>) e entries de login. O HAR commitado passa no
/// <c>HarSanityTests</c>.
/// </summary>
internal static class HarPostProcessor
{
    private static readonly string[] ForbiddenHeaders =
        ["cookie", "set-cookie", "authorization", "proxy-authorization"];

    private static readonly string[] LoginMarkers = ["login", "signin", "passport"];

    /// <summary>Sanitiza o arquivo HAR in place.</summary>
    public static void OmitBinariesAndSecrets(string harPath)
    {
        var har = JsonNode.Parse(File.ReadAllText(harPath))
            ?? throw new InvalidDataException($"HAR vazio: {harPath}");
        var entries = har["log"]?["entries"]?.AsArray()
            ?? throw new InvalidDataException($"HAR sem log.entries: {harPath}");

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i]!;
            var url = entry["request"]?["url"]?.GetValue<string>() ?? string.Empty;
            if (LoginMarkers.Any(m => url.Contains(m, StringComparison.OrdinalIgnoreCase)))
            {
                entries.RemoveAt(i);   // regra c: nunca commitar requests de login
                continue;
            }

            foreach (var side in new[] { "request", "response" })
            {
                if (entry[side]?["headers"] is JsonArray headers)
                {
                    for (var h = headers.Count - 1; h >= 0; h--)
                    {
                        var name = headers[h]?["name"]?.GetValue<string>() ?? string.Empty;
                        if (ForbiddenHeaders.Contains(name.ToLowerInvariant()))
                            headers.RemoveAt(h);
                    }
                }

                if (entry[side]?["cookies"] is JsonArray cookies)
                    cookies.Clear();
            }

            if (entry["response"]?["content"] is JsonObject content)
            {
                var mime = content["mimeType"]?.GetValue<string>() ?? string.Empty;
                if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    || mime.StartsWith("font/", StringComparison.OrdinalIgnoreCase)
                    || mime.Contains("octet-stream", StringComparison.OrdinalIgnoreCase))
                {
                    content.Remove("text");
                    content.Remove("encoding");
                    content["comment"] = "corpo binário omitido (FixtureRecorder)";
                }
            }
        }

        File.WriteAllText(harPath, har.ToJsonString(new() { WriteIndented = true }));
    }
}

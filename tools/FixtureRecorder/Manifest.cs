using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FixtureRecorder;

/// <summary>
/// Mantém o <c>fixtures.manifest.json</c> (spec 01-07, tarefa 1): upsert de entrada com sha256,
/// data de gravação e versão de seletores — o <c>FixturesManifestTests</c> valida tudo no CI.
/// </summary>
internal static class Manifest
{
    /// <summary>Insere/atualiza a entrada de <paramref name="relativeKey"/> (ex.: <c>rakumart/product_x.html</c>).</summary>
    public static void Upsert(string fixturesRoot, string relativeKey, string sourceUrl, string selectorsVersion, string? notes)
    {
        var manifestPath = Path.Combine(fixturesRoot, "fixtures.manifest.json");
        var manifest = File.Exists(manifestPath)
            ? JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject()
            : [];

        var filePath = Path.Combine(fixturesRoot, relativeKey.Replace('/', Path.DirectorySeparatorChar));
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(filePath)));

        manifest[relativeKey] = new JsonObject
        {
            ["sourceUrl"] = sourceUrl,
            ["recordedAt"] = DateTimeOffset.Now.ToString("O"),
            ["selectorsVersion"] = selectorsVersion,
            ["sha256"] = sha,
            ["notes"] = notes ?? "gravada pelo FixtureRecorder",
            ["anonymized"] = true,
            ["synthetic"] = false,
        };

        var ordered = new JsonObject();
        foreach (var key in manifest.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
            ordered[key] = manifest[key]!.DeepClone();

        File.WriteAllText(manifestPath, ordered.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + Environment.NewLine);
    }
}

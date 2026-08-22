using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Critério 9 do spec 01-07: PR que altera <c>Selectors/*.selectors.json</c> sem incrementar
/// <c>version</c> falha. Compara com <c>git show origin/main:&lt;arquivo&gt;</c>; sem git/origin
/// disponível (ex.: diretório sem repositório), o teste é SKIPPED com o motivo.
/// </summary>
[Trait("Category", "ScrapingCore")]
public sealed class SelectorsVersionBumpTests
{
    [SkippableTheory]
    [InlineData("rakumart")]
    [InlineData("aliexpress")]
    public void Alterar_o_json_de_seletores_exige_bump_de_version(string site)
    {
        var repoRoot = FixtureLoader.RepoRoot();
        var relPath = $"src/ChinaMarket.Scraping.Core/Selectors/{site}.selectors.json";
        var baseline = TryGitShow(repoRoot, $"origin/main:{relPath}");
        Skip.If(baseline is null, "git/origin/main indisponível (repositório não inicializado ou sem remote)");

        var current = File.ReadAllText(Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar)));
        if (Normalize(current) == Normalize(baseline!))
            return;   // arquivo não mudou — nada a exigir

        Version(current).Should().NotBe(Version(baseline!),
            $"{site}.selectors.json mudou em relação a origin/main — incremente o campo 'version' " +
            "(convenção AAAA-MM-DD.N) para os smoke tests e o manifesto rastrearem o drift");
    }

    private static string Version(string json)
    {
        using var doc = JsonDocument.Parse(json, new() { CommentHandling = JsonCommentHandling.Skip });
        return doc.RootElement.GetProperty("version").GetString() ?? string.Empty;
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static string? TryGitShow(string workingDir, string spec)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", ["show", spec])
            {
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (p is null)
                return null;
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return p.ExitCode == 0 ? stdout : null;
        }
        catch (SystemException)
        {
            return null;   // git ausente do PATH
        }
    }
}

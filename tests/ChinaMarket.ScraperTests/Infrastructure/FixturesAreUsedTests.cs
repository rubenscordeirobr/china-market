using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Regra (d) do manifesto (spec 01-07): cada fixture é referenciada por ≥ 1 teste — fixture órfã
/// falha aqui. A checagem varre os <c>*.cs</c> do projeto no código-fonte (presente no CI via checkout).
/// </summary>
[Trait("Category", "ScrapingCore")]
public sealed class FixturesAreUsedTests
{
    [Fact]
    public void Toda_fixture_e_referenciada_por_pelo_menos_um_teste()
    {
        var sourceRoot = FixtureLoader.SourceProjectRoot();
        var sources = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.EndsWith("FixturesAreUsedTests.cs", StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .ToArray();

        var orphans = new List<string>();
        foreach (var rel in FixtureLoader.AllFixtureFiles())
        {
            // "product_tws_multi-sku.embedded.json" → procura "product_tws_multi-sku.embedded";
            // cobre referências com e sem extensão (FixtureLoader.Html/Json vs File.ReadAllText).
            var stem = Path.GetFileNameWithoutExtension(rel);
            if (!sources.Any(s => s.Contains(stem, StringComparison.Ordinal)))
                orphans.Add(rel);
        }

        orphans.Should().BeEmpty(
            "fixture órfã: escreva um teste que a use ou remova-a (e atualize o fixtures.manifest.json)");
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Meta-testes do manifesto de fixtures (spec 01-07, tarefa 1): toda fixture está no manifesto e
/// vice-versa; o sha256 bate (edição manual sem atualizar o manifesto falha — critério 2); e o
/// conteúdo está anonimizado (sem e-mail/token/csrf/sessionId).
/// </summary>
[Trait("Category", "ScrapingCore")]
public sealed class FixturesManifestTests
{
    private static readonly JsonDocument Manifest = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(FixtureLoader.Root, "fixtures.manifest.json")));

    private static IReadOnlyList<string> ManifestKeys =>
        Manifest.RootElement.EnumerateObject().Select(p => p.Name).ToArray();

    [Fact]
    public void Toda_fixture_no_disco_tem_entrada_no_manifesto()
    {
        FixtureLoader.AllFixtureFiles().Should().BeSubsetOf(ManifestKeys,
            "toda fixture nova precisa de entrada no fixtures.manifest.json (FixtureRecorder faz isso)");
    }

    [Fact]
    public void Toda_entrada_do_manifesto_tem_arquivo_no_disco()
    {
        ManifestKeys.Should().BeSubsetOf(FixtureLoader.AllFixtureFiles(),
            "entrada órfã no manifesto: fixture removida sem atualizar o fixtures.manifest.json");
    }

    [Fact]
    public void Sha256_de_cada_fixture_bate_com_o_manifesto()
    {
        foreach (var prop in Manifest.RootElement.EnumerateObject())
        {
            var path = Path.Combine(FixtureLoader.Root, prop.Name.Replace('/', Path.DirectorySeparatorChar));
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            actual.Should().Be(prop.Value.GetProperty("sha256").GetString(),
                $"a fixture {prop.Name} foi editada sem atualizar o sha256 no manifesto");
        }
    }

    [Fact]
    public void Manifesto_tem_campos_obrigatorios_em_toda_entrada()
    {
        foreach (var prop in Manifest.RootElement.EnumerateObject())
        {
            prop.Value.GetProperty("recordedAt").GetDateTimeOffset().Should().BeBefore(DateTimeOffset.UtcNow.AddDays(1));
            prop.Value.GetProperty("selectorsVersion").GetString().Should().NotBeNullOrWhiteSpace();
            prop.Value.GetProperty("anonymized").GetBoolean().Should().BeTrue(
                $"fixture {prop.Name} não pode ser commitada sem anonimização");
        }
    }

    [Theory]
    [InlineData(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "e-mail")]
    [InlineData(@"(?i)set-cookie|authorization|csrf|session_?id|access_token|api[_-]?key|passw(or)?d", "token/segredo")]
    public void Nenhuma_fixture_contem_dado_sensivel(string pattern, string kind)
    {
        var regex = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(5));
        foreach (var rel in FixtureLoader.AllFixtureFiles())
        {
            var content = File.ReadAllText(Path.Combine(FixtureLoader.Root, rel));
            regex.IsMatch(content).Should().BeFalse(
                $"a fixture {rel} contém {kind} — rodar FixtureRecorder --strip/Anonymizer antes de commitar");
        }
    }

    [Fact]
    public void Html_de_fixture_respeita_o_limite_de_tamanho_de_1_5_MB()
    {
        foreach (var rel in FixtureLoader.AllFixtureFiles().Where(f => f.EndsWith(".html", StringComparison.Ordinal)))
        {
            new FileInfo(Path.Combine(FixtureLoader.Root, rel)).Length.Should().BeLessThan(1_572_864,
                $"{rel} excede 1,5 MB — usar FixtureRecorder --strip (remove scripts de terceiros e base64)");
        }
    }
}

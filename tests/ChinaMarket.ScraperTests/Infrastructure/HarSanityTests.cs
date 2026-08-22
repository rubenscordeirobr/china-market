using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Sanidade dos HARs commitados (spec 01-07): sem headers sensíveis
/// (<c>Cookie</c>/<c>Set-Cookie</c>/<c>Authorization</c>), sem corpos binários
/// (<c>image/*</c>/<c>font/*</c>) e sem requests de login.
/// </summary>
[Trait("Category", "ScrapingCore")]
public sealed class HarSanityTests
{
    private static readonly string[] ForbiddenHeaders = ["cookie", "set-cookie", "authorization", "proxy-authorization"];

    public static IEnumerable<object[]> AllHars() =>
        Directory.EnumerateFiles(FixtureLoader.Root, "*.har", SearchOption.AllDirectories)
            .Select(f => new object[] { Path.GetRelativePath(FixtureLoader.Root, f).Replace('\\', '/') });

    [Fact]
    public void Existe_ao_menos_um_har_commitado()
    {
        AllHars().Should().NotBeEmpty("o padrão de replay exige ao menos 1 HAR em Fixtures/{site}/har/");
    }

    [Theory]
    [MemberData(nameof(AllHars))]
    public void Har_nao_contem_headers_sensiveis_binarios_nem_login(string rel)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureLoader.Root, rel)));
        var entries = doc.RootElement.GetProperty("log").GetProperty("entries");
        entries.GetArrayLength().Should().BeGreaterThan(0);

        foreach (var entry in entries.EnumerateArray())
        {
            var url = entry.GetProperty("request").GetProperty("url").GetString()!;
            url.Should().NotContainAny(["login", "signin", "passport"],
                $"HAR {rel} não pode conter requests de login (regra c do manifesto)");

            foreach (var side in new[] { "request", "response" })
            {
                foreach (var header in entry.GetProperty(side).GetProperty("headers").EnumerateArray())
                {
                    ForbiddenHeaders.Should().NotContain(header.GetProperty("name").GetString()!.ToLowerInvariant(),
                        $"HAR {rel} contém header sensível em {side} — rodar HarPostProcessor.OmitBinariesAndSecrets");
                }
            }

            var content = entry.GetProperty("response").GetProperty("content");
            var mime = content.TryGetProperty("mimeType", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || mime.StartsWith("font/", StringComparison.OrdinalIgnoreCase))
            {
                var hasBody = content.TryGetProperty("text", out var text) && !string.IsNullOrEmpty(text.GetString());
                hasBody.Should().BeFalse($"HAR {rel} contém corpo binário ({mime}) — deve ser omitido (Content = Omit)");
            }
        }
    }
}

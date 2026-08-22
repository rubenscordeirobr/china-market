using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Fixtures envelhecem (riscos do spec 01-07): &gt; 90 dias desde <c>recordedAt</c> emite WARNING no
/// output do teste — nunca falha (o guarda real contra drift é o smoke diário).
/// </summary>
/// <param name="output">Output do xUnit (visível com <c>--logger "console;verbosity=detailed"</c>).</param>
[Trait("Category", "ScrapingCore")]
public sealed class FixtureAgeWarningTests(ITestOutputHelper output)
{
    [Fact]
    public void Fixtures_com_mais_de_90_dias_geram_warning_nao_falha()
    {
        using var manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(FixtureLoader.Root, "fixtures.manifest.json")));

        var stale = 0;
        foreach (var prop in manifest.RootElement.EnumerateObject())
        {
            var age = DateTimeOffset.UtcNow - prop.Value.GetProperty("recordedAt").GetDateTimeOffset();
            if (age <= TimeSpan.FromDays(90))
                continue;
            stale++;
            output.WriteLine($"WARNING: fixture {prop.Name} tem {age.Days} dias — regravar com o FixtureRecorder");
        }

        output.WriteLine(stale == 0
            ? "OK: nenhuma fixture com mais de 90 dias."
            : $"{stale} fixture(s) velhas — o smoke diário é a rede de segurança até a regravação.");
    }
}

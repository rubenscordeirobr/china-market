using System.Globalization;
using System.Text;
using ChinaMarket.Scraping.Core.Selectors;

namespace ChinaMarket.ScraperTests.Smoke;

/// <summary>
/// Relatório de drift de seletores (spec 01-07, tarefa 6): tabela Markdown
/// <c>key | css/role | count | status</c> + screenshot opcional. Gerado pelo smoke diário
/// (artefato do CI em <c>test-results/</c>); a fase 06 reutiliza no <c>SelectorSmokeJob</c> do Hangfire.
/// </summary>
/// <param name="site">Site verificado (ex.: <c>rakumart</c>).</param>
/// <param name="selectorsVersion">Versão do <c>{site}.selectors.json</c> usado.</param>
/// <param name="url">URL real aberta na verificação.</param>
public sealed class SelectorDriftReport(string site, string selectorsVersion, string url)
{
    private readonly List<(string Key, SelectorDef Def, int Count)> _rows = [];

    /// <summary>Screenshot da página (PNG), salvo ao lado do Markdown quando presente.</summary>
    public byte[]? Screenshot { get; set; }

    /// <summary>Seletores <c>required</c> com <c>count == 0</c> (drift detectado).</summary>
    public IReadOnlyList<string> Missing =>
        _rows.Where(r => r.Def.Required && r.Count == 0).Select(r => r.Key).ToArray();

    /// <summary>Registra o resultado da contagem de um seletor.</summary>
    public void Add(string key, SelectorDef def, int count) => _rows.Add((key, def, count));

    /// <summary>Markdown do relatório (também devolvido por <see cref="WriteAsync"/>).</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# Drift de seletores — {site} (v{selectorsVersion})\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"- URL: `{url}`\n");
        sb.Append(CultureInfo.InvariantCulture, $"- Verificado em: {DateTimeOffset.UtcNow:u}\n");
        sb.Append(CultureInfo.InvariantCulture, $"- Seletores required ausentes: **{Missing.Count}**\n\n");
        sb.Append("| key | css/role | count | status |\n|---|---|---:|---|\n");
        foreach (var (key, def, count) in _rows)
        {
            var locator = def.Css ?? (def.Role is not null ? $"role={def.Role}[name={def.Name}]" : $"text={def.Text}");
            var status = count > 0 ? "OK" : def.Required ? "**MISSING**" : "ausente (opcional)";
            sb.Append(CultureInfo.InvariantCulture, $"| {key} | `{locator}` | {count} | {status} |\n");
        }

        if (Screenshot is not null)
            sb.Append(CultureInfo.InvariantCulture, $"\n![screenshot]({ScreenshotName})\n");
        return sb.ToString();
    }

    private string ScreenshotName => $"drift-{site}.png";

    /// <summary>Grava o Markdown (e o screenshot, se houver) em <paramref name="path"/>.</summary>
    public async Task WriteAsync(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, ToMarkdown());
        if (Screenshot is not null)
            await File.WriteAllBytesAsync(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, ScreenshotName), Screenshot);
    }
}

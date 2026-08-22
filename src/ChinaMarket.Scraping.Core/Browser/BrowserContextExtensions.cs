using System.Globalization;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Browser;

/// <summary>Playwright Tracing ligado apenas em falhas (§7): salva <c>trace.zip</c> quando a ação lança.</summary>
public static class BrowserContextExtensions
{
    /// <summary>
    /// Executa <paramref name="action"/> com tracing (screenshots + snapshots). Se a ação lançar,
    /// grava o trace em <c>{traceDir}/{scrapeRunId}/{timestamp}.zip</c> e relança; em sucesso o
    /// trace é descartado.
    /// </summary>
    public static async Task WithTracingOnFailureAsync(
        this IBrowserContext context, Func<Task> action, string traceDir, long scrapeRunId)
    {
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true });
        try
        {
            await action();
            await context.Tracing.StopAsync();
        }
        catch
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            var file = Path.Combine(traceDir, scrapeRunId.ToString(CultureInfo.InvariantCulture), stamp + ".zip");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await context.Tracing.StopAsync(new() { Path = file });
            throw;
        }
    }
}

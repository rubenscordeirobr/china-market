namespace ChinaMarket.Scraping.Core.Browser;

/// <summary>Opções do pool de browsers (seção <c>Browser</c> do appsettings).</summary>
public sealed class BrowserOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Browser";

    /// <summary>Perfil default de lançamento.</summary>
    public BrowserLaunchProfile DefaultProfile { get; init; } = BrowserLaunchProfile.HeadlessNew;

    /// <summary>N contexts simultâneos por browser.</summary>
    public int MaxContexts { get; init; } = 4;

    /// <summary>Caminho do executável; normalmente <c>null</c> (usa <c>PLAYWRIGHT_BROWSERS_PATH</c>).</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Playwright Tracing ligado em falhas (§7).</summary>
    public bool TracingOnFailure { get; init; } = true;

    /// <summary>Diretório onde os <c>trace.zip</c> são gravados.</summary>
    public string TraceDir { get; init; } = "/tmp/chinamarket/traces";
}

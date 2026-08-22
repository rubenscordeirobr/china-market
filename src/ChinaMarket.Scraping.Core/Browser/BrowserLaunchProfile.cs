namespace ChinaMarket.Scraping.Core.Browser;

/// <summary>Perfil de lançamento do Chromium.</summary>
public enum BrowserLaunchProfile
{
    /// <summary>Headless clássico do Playwright.</summary>
    Headless,

    /// <summary>Chromium com <c>--headless=new</c> (fingerprint mais próximo do headed).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
        Justification = "Nome definido no spec 01-01; refere-se ao modo do Chromium '--headless=new'")]
    HeadlessNew,

    /// <summary>Com janela — permitido apenas em Development (debug e SelectorProbe).</summary>
    Headed,
}

namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>Classificação da resposta pelo <see cref="BlockDetector"/> (§5.1 D4).</summary>
public enum BlockSignal
{
    /// <summary>Resposta normal.</summary>
    None,

    /// <summary>DOM suspeito de vazio (HTML curto) — não lança; o scraper decide.</summary>
    SuspiciousEmpty,

    /// <summary>Marcador de CAPTCHA no HTML.</summary>
    Captcha,

    /// <summary>Redirecionado para página de login.</summary>
    LoginRedirect,

    /// <summary>HTTP 403 · 429 · 503.</summary>
    HardBlock,
}

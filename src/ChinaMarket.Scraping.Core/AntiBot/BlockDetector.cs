using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>
/// Detecção de bloqueio (§5.1 D4: "403 · 429 · captcha · redirect login · DOM vazio").
/// Os marcadores vêm de configuração e podem crescer sem deploy de código.
/// </summary>
public sealed class BlockDetector(IOptions<BlockDetectorOptions> opt)
{
    /// <summary>Classifica a resposta de uma navegação.</summary>
    /// <param name="resp">Resposta principal (pode ser nula em navegações same-document).</param>
    /// <param name="html">Conteúdo da página após o load.</param>
    /// <param name="finalUrl">URL final (pós-redirects).</param>
    public BlockSignal Inspect(IResponse? resp, string html, string finalUrl)
    {
        if (resp is { Status: 403 or 429 or 503 })
            return BlockSignal.HardBlock;
        if (opt.Value.LoginUrlFragments.Any(f => finalUrl.Contains(f, StringComparison.OrdinalIgnoreCase)))
            return BlockSignal.LoginRedirect;
        if (opt.Value.CaptchaMarkers.Any(m => html.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return BlockSignal.Captcha;
        if (html.Length < opt.Value.MinHtmlLength)
            return BlockSignal.SuspiciousEmpty;
        return BlockSignal.None;
    }
}

/// <summary>
/// Opções do detector (seção <c>BlockDetector</c>). <c>punish?x5secdata</c>/<c>_____tmd_____</c>/
/// <c>baxia</c> são marcadores conhecidos do anti-bot Alibaba (AliExpress).
/// </summary>
public sealed class BlockDetectorOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "BlockDetector";

    /// <summary>HTML menor que isso é considerado <see cref="BlockSignal.SuspiciousEmpty"/>.</summary>
    public int MinHtmlLength { get; init; } = 2_000;

    /// <summary>Substrings de HTML que indicam CAPTCHA.</summary>
    public string[] CaptchaMarkers { get; init; } =
        ["captcha", "punish?x5secdata", "_____tmd_____", "baxia-dialog", "nc_1_n1z", "verify you are human"];

    /// <summary>Fragmentos de URL que indicam redirect para login.</summary>
    public string[] LoginUrlFragments { get; init; } = ["/login", "/passport/", "/account/signin"];
}

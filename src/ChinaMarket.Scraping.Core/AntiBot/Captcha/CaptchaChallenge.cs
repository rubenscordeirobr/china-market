using ChinaMarket.Core.Enums;

namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>Um desafio de CAPTCHA detectado durante um run (§5.1 L5).</summary>
/// <param name="Id">Id do desafio (vira o id do <c>captcha_request</c> na fila humana).</param>
/// <param name="Platform">Plataforma onde apareceu.</param>
/// <param name="Kind">Tipo do desafio (ex.: <c>slider</c>).</param>
/// <param name="PageUrl">URL da página com o desafio.</param>
/// <param name="ScreenshotPath">Screenshot gravado no TraceDir.</param>
/// <param name="SessionId">Sessão de bot em uso (<c>Guid.Empty</c> quando não rastreada).</param>
/// <param name="ScrapeRunId">Run em andamento.</param>
public sealed record CaptchaChallenge(
    Guid Id,
    PlatformCode Platform,
    string Kind,
    string PageUrl,
    string ScreenshotPath,
    Guid SessionId,
    long ScrapeRunId);

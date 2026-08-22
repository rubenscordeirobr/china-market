using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>
/// Solver de CAPTCHA (§5.1 L5). Fase 01: apenas <see cref="NoopCaptchaSolver"/> (API) e
/// <see cref="HumanQueueCaptchaSolver"/> (fila humana); o solver pago (CapSolver/2Captcha) chega
/// na fase 06. O <c>SliderCaptchaHandler</c> tenta os solvers de API antes do humano.
/// </summary>
public interface ICaptchaSolver
{
    /// <summary>Nome do solver: <c>capsolver</c> | <c>2captcha</c> | <c>human</c> | <c>noop</c>.</summary>
    public string Name { get; }

    /// <summary>Tenta resolver o desafio na página; nunca lança por falha do desafio (devolve <c>Solved=false</c>).</summary>
    public Task<CaptchaResult> SolveAsync(CaptchaChallenge challenge, IPage page, CancellationToken ct);
}

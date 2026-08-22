using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>
/// Fase 01: nenhum provedor de solver contratado. Retorna <c>Unsolved</c> para o handler cair na
/// fila humana. O <c>CapSolverClient</c> real chega na fase 06.
/// </summary>
public sealed class NoopCaptchaSolver : ICaptchaSolver
{
    /// <inheritdoc />
    public string Name => "noop";

    /// <inheritdoc />
    public Task<CaptchaResult> SolveAsync(CaptchaChallenge challenge, IPage page, CancellationToken ct) =>
        Task.FromResult(new CaptchaResult(false, Name, Error: "sem solver de API configurado"));
}

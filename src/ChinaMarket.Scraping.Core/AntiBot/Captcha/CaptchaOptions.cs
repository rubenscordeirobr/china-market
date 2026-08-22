namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>Opções da fila humana de CAPTCHA (seção <c>Captcha</c> do appsettings).</summary>
public sealed class CaptchaOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Captcha";

    /// <summary>Quanto tempo o worker espera um humano resolver antes de marcar <c>Expired</c>.</summary>
    public TimeSpan HumanTimeout { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>Intervalo de polling do estado da página durante a espera.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// CSS que identifica o desafio na página (desapareceu = resolvido). Vive em configuração —
    /// como os <c>CaptchaMarkers</c> do <c>BlockDetector</c> — para crescer sem deploy.
    /// </summary>
    public string ChallengeCss { get; init; } = "#nc_1_n1z, #baxia-dialog, iframe[src*='punish']";
}

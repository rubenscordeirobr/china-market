namespace ChinaMarket.Scraping.Core.AntiBot.Captcha;

/// <summary>Resultado de uma tentativa de resolver um CAPTCHA.</summary>
/// <param name="Solved">Se a página voltou ao normal.</param>
/// <param name="Solver">Nome do solver que tentou (<c>capsolver</c>/<c>2captcha</c>/<c>human</c>/<c>noop</c>).</param>
/// <param name="Token">Token devolvido por solvers de API (quando aplicável).</param>
/// <param name="Error">Motivo da falha (quando <paramref name="Solved"/> = falso).</param>
public sealed record CaptchaResult(bool Solved, string Solver, string? Token = null, string? Error = null);

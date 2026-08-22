using ChinaMarket.Scraping.Core.AntiBot;

namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// Bloqueio detectado (HardBlock/Captcha/LoginRedirect). <b>Não</b> entra no retry — sobe, o
/// circuit breaker conta e a sessão é liberada como <c>Blocked</c> (01-02).
/// </summary>
public sealed class BlockedException(string domain, BlockSignal signal, string url, int? status)
    : Exception($"Bloqueio {signal} em {domain} ({status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "sem status"}) url={url}")
{
    /// <summary>Host bloqueado.</summary>
    public string Domain { get; } = domain;

    /// <summary>Sinal classificado pelo <see cref="BlockDetector"/>.</summary>
    public BlockSignal Signal { get; } = signal;

    /// <summary>URL requisitada.</summary>
    public string Url { get; } = url;

    /// <summary>Status HTTP, quando houver.</summary>
    public int? HttpStatus { get; } = status;
}

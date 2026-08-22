namespace ChinaMarket.Core.Fx;

/// <summary>
/// Opções de câmbio (seção <c>Fx</c> do appsettings). Thresholds e TTLs nunca são hard-coded:
/// cache de 15 min e staleness máximo vêm daqui (arquitetura §2.3).
/// </summary>
public sealed class FxOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Fx";

    /// <summary>URL base da AwesomeAPI.</summary>
    public string AwesomeApiBaseUrl { get; init; } = "https://economia.awesomeapi.com.br";

    /// <summary>Token opcional (via user-secrets/env <c>Fx__AwesomeApiToken</c>); sem token há rate limit público.</summary>
    public string? AwesomeApiToken { get; init; }

    /// <summary>TTL do cache Redis das cotações (arquitetura §2.3: 15 min).</summary>
    public TimeSpan CacheTtl { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Idade máxima aceita para a cotação do banco; acima disso, <c>GetAsync</c> lança.</summary>
    public TimeSpan MaxStaleness { get; init; } = TimeSpan.FromHours(6);

    /// <summary>Cron do <c>FxRateRefreshJob</c> (a cada 15 min).</summary>
    public string RefreshCron { get; init; } = "*/15 * * * *";
}

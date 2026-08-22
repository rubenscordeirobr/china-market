using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.Resilience;

namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>Nenhum proxy saudável disponível para a política pedida (país/health).</summary>
public sealed class NoProxyAvailableException(PlatformCode platform)
    : ScrapeInfrastructureException($"Nenhum proxy saudável disponível para {platform}.")
{
    /// <summary>Plataforma que pediu o proxy.</summary>
    public PlatformCode Platform { get; } = platform;
}

/// <summary>Nenhuma conta ativa disponível para a plataforma (login/compra exigem conta).</summary>
public sealed class NoAccountAvailableException(PlatformCode platform)
    : ScrapeInfrastructureException($"Nenhuma conta ativa disponível para {platform}.")
{
    /// <summary>Plataforma que pediu a conta.</summary>
    public PlatformCode Platform { get; } = platform;
}

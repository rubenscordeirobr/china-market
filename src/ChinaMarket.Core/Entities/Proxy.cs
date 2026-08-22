using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Proxy do pool anti-bot (arquitetura §5). Tabela <c>proxy</c>.</summary>
public sealed class Proxy
{
    public int Id { get; set; }
    public string Host { get; set; } = null!;
    public int Port { get; set; }
    public ProxyType Type { get; set; }

    /// <summary>País do IP em ISO 3166-1 alpha-2 (<c>char(2)</c>).</summary>
    public string Country { get; set; } = null!;

    public int HealthScore { get; set; } = 100;
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? BannedUntil { get; set; }

    /// <summary>Usuário de autenticação do proxy (quando exigido pelo provedor). Nulo em proxies abertos.</summary>
    public string? Username { get; set; }

    /// <summary>Senha do proxy cifrada com Data Protection (propósito <c>proxy-credentials</c>) — nunca em claro.</summary>
    public string? PasswordEncrypted { get; set; }
}

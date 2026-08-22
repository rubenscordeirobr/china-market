namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>Configuração do <c>SessionManager</c> (seção <c>Sessions</c> do appsettings).</summary>
public sealed class SessionOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Sessions";

    /// <summary>Rotação: acima disso a sessão vira <c>Expired</c> no release (§5.1 D3).</summary>
    public int MaxRequestsPerSession { get; init; } = 400;

    /// <summary>Validade de uma sessão.</summary>
    public TimeSpan SessionTtl { get; init; } = TimeSpan.FromHours(12);

    /// <summary>Mesmo IP por sessão por ≥ este tempo (§5.1 B3).</summary>
    public TimeSpan StickyMin { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Cooldown de conta após bloqueio (job de reativação, fora deste spec).</summary>
    public TimeSpan AccountCooldownAfterBlock { get; init; } = TimeSpan.FromHours(2);

    /// <summary>Política por plataforma (chave = <see cref="ChinaMarket.Core.Enums.PlatformCode"/> como texto).</summary>
    public Dictionary<string, PlatformSessionPolicy> Platforms { get; init; } = new(StringComparer.Ordinal)
    {
        ["Rakumart"] = new(RequiresProxy: false, ProxyCountry: null, RequiresAccount: false),
        ["AliExpress"] = new(RequiresProxy: true, ProxyCountry: "BR", RequiresAccount: false),
        ["Shopee"] = new(RequiresProxy: true, ProxyCountry: "BR", RequiresAccount: true),
        ["MercadoLivre"] = new(RequiresProxy: true, ProxyCountry: "BR", RequiresAccount: false),
    };
}

/// <summary>Política de sessão de uma plataforma.</summary>
/// <param name="RequiresProxy">Exige proxy (falso = usa o IP do servidor).</param>
/// <param name="ProxyCountry">País do proxy (ISO alpha-2) ou nulo para qualquer.</param>
/// <param name="RequiresAccount">Exige conta logada (compra sempre exige, independente disto).</param>
public sealed record PlatformSessionPolicy(bool RequiresProxy, string? ProxyCountry, bool RequiresAccount);

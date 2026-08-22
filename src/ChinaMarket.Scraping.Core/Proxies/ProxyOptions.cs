namespace ChinaMarket.Scraping.Core.Proxies;

/// <summary>Configuração do pool de proxies (seção <c>Proxies</c> do appsettings).</summary>
public sealed class ProxyOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Proxies";

    /// <summary>Health mínimo para um proxy ser elegível a lease.</summary>
    public int MinHealthToLease { get; init; } = 40;

    /// <summary>TTL do lock Redis <c>proxy:lease:{id}</c> (sticky por sessão, §5.1 L2).</summary>
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>Duração da quarentena aplicada ao proxy após um <c>Blocked</c>.</summary>
    public TimeSpan QuarantineAfterBlock { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Arquivo JSON de import (<c>[{host,port,user,pass,type,country}]</c>); nulo desliga o importador.</summary>
    public string? ImportFile { get; init; }
}

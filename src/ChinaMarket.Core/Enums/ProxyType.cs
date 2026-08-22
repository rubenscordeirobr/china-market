namespace ChinaMarket.Core.Enums;

/// <summary>Tipo de proxy do pool anti-bot (arquitetura §5). Persistido como texto.</summary>
public enum ProxyType
{
    /// <summary>IP residencial (menor taxa de bloqueio, maior custo).</summary>
    Residential,

    /// <summary>IP de datacenter (barato, mais fácil de bloquear).</summary>
    Datacenter,
}

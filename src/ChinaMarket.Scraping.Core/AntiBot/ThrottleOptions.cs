namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>Opções do token bucket por domínio (seção <c>Throttle</c> do appsettings — §5.1 C1).</summary>
public sealed class ThrottleOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Throttle";

    /// <summary>Chave = host. <c>Capacity</c> = burst, <c>RefillPerSec</c> = taxa sustentada.</summary>
    public Dictionary<string, BucketRule> Domains { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["www.rakumart.com.br"] = new(Capacity: 3, RefillPerSec: 0.5),   // ~1 req / 2 s
        ["pt.aliexpress.com"] = new(Capacity: 2, RefillPerSec: 0.33),    // ~1 req / 3 s
        ["www.aliexpress.com"] = new(Capacity: 2, RefillPerSec: 0.33),
    };

    /// <summary>Regra usada para domínios não listados.</summary>
    public BucketRule Default { get; init; } = new(2, 0.25);
}

/// <summary>Regra de um bucket: capacidade (burst) e taxa de recarga por segundo.</summary>
/// <param name="Capacity">Tokens máximos acumuláveis.</param>
/// <param name="RefillPerSec">Tokens recarregados por segundo.</param>
public sealed record BucketRule(int Capacity, double RefillPerSec);

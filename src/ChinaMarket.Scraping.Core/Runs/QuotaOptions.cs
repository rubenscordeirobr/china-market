namespace ChinaMarket.Scraping.Core.Runs;

/// <summary>
/// Limites diários de coleta por plataforma (§5.1 C3: "horários plausíveis, volume diário limitado").
/// Seção <c>Quota</c> do appsettings.
/// </summary>
public sealed class QuotaOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Quota";

    /// <summary>Páginas navegadas por dia (BRT) por plataforma; ausente = sem limite.</summary>
    public Dictionary<string, int> MaxPagesPerDay { get; init; } = new(StringComparer.Ordinal)
    {
        ["Rakumart"] = 4000,
        ["AliExpress"] = 2500,
        ["Shopee"] = 300,
        ["MercadoLivre"] = 5000,
    };

    /// <summary>
    /// Janela horária permitida em America/Sao_Paulo (§5.1 C3). Classe própria em vez da tupla do
    /// spec — o binder de configuração não liga tuplas.
    /// </summary>
    public QuotaWindow AllowedWindowLocal { get; init; } = new();
}

/// <summary>Janela horária local permitida (hora inicial inclusiva, final exclusiva).</summary>
public sealed class QuotaWindow
{
    /// <summary>Hora local (BRT) a partir da qual runs podem executar.</summary>
    public int StartHour { get; init; } = 6;

    /// <summary>Hora local (BRT) a partir da qual runs <b>não</b> executam mais.</summary>
    public int EndHour { get; init; } = 23;
}

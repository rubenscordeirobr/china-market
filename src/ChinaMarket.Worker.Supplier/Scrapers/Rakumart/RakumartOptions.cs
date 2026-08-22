using ChinaMarket.Core.Enums;

namespace ChinaMarket.Worker.Supplier.Scrapers.Rakumart;

/// <summary>Opções do scraper Rakumart (seção <c>Rakumart</c> do appsettings).</summary>
public sealed class RakumartOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Rakumart";

    /// <summary>Máximo de cliques em opções de SKU por produto (variações lazy).</summary>
    public int MaxSkuClicks { get; init; } = 12;

    /// <summary>
    /// Moeda dos preços exibidos. HIPÓTESE (dia 1 pendente): CNY. Se o site só exibir BRL
    /// convertido, trocar para BRL — o parser então registra <c>attributes.priceNote =
    /// "brl_converted_by_site"</c> e o MarginCalculator (02-06) usa fx = 1.
    /// </summary>
    public Currency DefaultCurrency { get; init; } = Currency.CNY;

    /// <summary>
    /// Frete consolidado por kg (BRL) quando o site não exibe estimativa; <c>null</c> → a fase 02
    /// usa tabela própria.
    /// </summary>
    public decimal? ShippingPerKgBrl { get; init; }
}

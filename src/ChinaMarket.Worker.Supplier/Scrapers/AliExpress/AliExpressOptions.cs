namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>Opções do scraper AliExpress (seção <c>AliExpress</c> do appsettings).</summary>
public sealed class AliExpressOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "AliExpress";

    /// <summary>
    /// Opção preferida de "Enviar de". <c>China</c> = preço base, comparável com Rakumart;
    /// <c>Brasil</c> = estoque local, sem Remessa Conforme (§2.3 — a fase 02 lê
    /// <c>attributes.shipsFrom</c> ao calcular imposto).
    /// </summary>
    public string? PreferredShipsFrom { get; init; } = "China";

    /// <summary>Máximo de variações (SKUs) gravadas por produto; o excedente é truncado.</summary>
    public int MaxSkuPerProduct { get; init; } = 60;

    /// <summary>
    /// Orçamento total do <c>SliderCaptchaHandler</c> por desafio (API + fila humana). A espera de
    /// polling da fila em si vem de <c>CaptchaOptions.HumanTimeout</c>.
    /// </summary>
    public TimeSpan CaptchaHumanTimeout { get; init; } = TimeSpan.FromMinutes(4);
}

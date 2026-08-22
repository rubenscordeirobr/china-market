namespace ChinaMarket.Core.Observability;

/// <summary>
/// <see cref="System.Diagnostics.ActivitySource"/> único da plataforma para spans customizados
/// (ex.: <c>scrape.page</c>, <c>purchase.step</c>); registrado no tracing por
/// <see cref="ObservabilityExtensions.AddChinaMarketTelemetry"/>.
/// </summary>
public static class ChinaMarketActivitySource
{
    /// <summary>Nome da source (usado por <c>AddSource</c>).</summary>
    public const string Name = "ChinaMarket";

    /// <summary>Instância compartilhada — nunca descartar (vive pelo processo inteiro).</summary>
    public static readonly System.Diagnostics.ActivitySource Instance = new(Name, "1.0.0");
}

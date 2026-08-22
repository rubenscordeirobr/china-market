namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>Delays com jitter humano (§5.1 C2: 1,5–6 s antes de cada navegação).</summary>
public static class HumanDelay
{
    private static readonly AsyncLocal<double?> ScaleLocal = new();

    /// <summary>
    /// Escala de tempo aplicada a todos os delays no fluxo assíncrono corrente (default 1.0;
    /// 0 zera os delays). Hook para testes rápidos (usado pelo 01-07); por ser
    /// <see cref="AsyncLocal{T}"/>, não vaza entre testes/execuções paralelas.
    /// </summary>
    public static double Scale
    {
        get => ScaleLocal.Value ?? 1.0;
        set => ScaleLocal.Value = value;
    }

    /// <summary>Delay uniforme entre <paramref name="minMs"/> e <paramref name="maxMs"/> (respeita <see cref="Scale"/>).</summary>
    public static Task RandomAsync(int minMs, int maxMs, CancellationToken ct)
    {
        var ms = (int)(System.Random.Shared.Next(minMs, maxMs) * Scale);
        return ms <= 0 ? Task.CompletedTask : Task.Delay(ms, ct);
    }

    /// <summary>
    /// Distribuição log-normal truncada: maioria das amostras perto do mínimo, cauda longa até o
    /// máximo (mediana &lt; média — mais humano que uniforme). Respeita <see cref="Scale"/>.
    /// </summary>
    public static int Sample(int minMs, int maxMs)
    {
        var u = System.Random.Shared.NextDouble();
        var floor = Math.Exp(-2.0);
        var norm = (Math.Exp(-2.0 * u) - floor) / (1.0 - floor); // massa concentrada perto de 0
        return (int)((minMs + ((maxMs - minMs) * norm)) * Scale);
    }

    /// <summary>Compatibilidade com o texto do agente (<c>HumanDelay.Random(1500, 6000)</c>).</summary>
    public static Task Random(int minMs, int maxMs) => RandomAsync(minMs, maxMs, CancellationToken.None);
}

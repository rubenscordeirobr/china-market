using System.Diagnostics.Metrics;

namespace ChinaMarket.Core.Observability;

/// <summary>
/// Métricas nomeadas da plataforma (arquitetura §5.3). As "taxas" (<c>scrape_success_rate</c> etc.)
/// são <b>derivadas</b> no backend (Seq/Grafana) a partir de contadores com tags — a convenção OTel é
/// exportar contadores, não razões; as descrições registram a fórmula.
/// </summary>
public sealed class ChinaMarketMetrics : IDisposable
{
    /// <summary>Nome do <see cref="Meter"/> (usado por <c>AddMeter</c> e <c>dotnet-counters</c>).</summary>
    public const string MeterName = "ChinaMarket";

    private readonly Meter _meter = new(MeterName, "1.0.0");

    // Scraping

    /// <summary>Páginas raspadas. Tags: platform, outcome=success|failed|blocked.</summary>
    public Counter<long> ScrapePages { get; }

    /// <summary>Bloqueios detectados. Tags: platform, proxy, signal=HardBlock|Captcha|SuspiciousEmpty.</summary>
    public Counter<long> BlocksDetected { get; }

    /// <summary>CAPTCHAs encontrados. Tags: platform, solver=api|human.</summary>
    public Counter<long> CaptchasSolved { get; }

    /// <summary>Tempo de página em ms. Tags: platform, page_type.</summary>
    public Histogram<double> PageTimeMs { get; }

    // Sessões / proxies (spec 01-02)

    /// <summary>Sessões adquiridas via SessionManager. Tags: platform, reused=True|False.</summary>
    public Counter<long> SessionsAcquired { get; }

    /// <summary>Liberações de sessão. Tags: platform, outcome=Ok|Blocked|Suspicious|NetworkError|SessionExpired|Cancelled.</summary>
    public Counter<long> SessionReleases { get; }

    /// <summary>Health score atual de um proxy após um report. Tags: proxy=host:port.</summary>
    public Histogram<int> ProxyHealth { get; }

    // Compra

    /// <summary>Duração de cada passo de compra em ms. Tags: platform, step.</summary>
    public Histogram<double> PurchaseStepDurationMs { get; }

    /// <summary>Desfechos de compra. Tags: platform, status=Completed|Failed|Cancelled.</summary>
    public Counter<long> PurchaseOutcomes { get; }

    // Match

    /// <summary>Veredictos do funil de match. Tags: status=auto|review|rejected, method.</summary>
    public Counter<long> MatchVerdicts { get; }

    /// <summary>Tokens de LLM consumidos. Tags: model, kind=input|output.</summary>
    public Counter<long> LlmTokens { get; }

    /// <summary>Cria os instrumentos no meter <see cref="MeterName"/>.</summary>
    public ChinaMarketMetrics()
    {
        ScrapePages = _meter.CreateCounter<long>("chinamarket.scrape.pages", "page",
            "Páginas raspadas; scrape_success_rate = success / total");
        BlocksDetected = _meter.CreateCounter<long>("chinamarket.scrape.blocks", "block",
            "Bloqueios detectados; block_rate_by_proxy = blocks / pages por proxy");
        CaptchasSolved = _meter.CreateCounter<long>("chinamarket.scrape.captchas", "captcha",
            "CAPTCHAs encontrados; captcha_rate = captchas / pages");
        PageTimeMs = _meter.CreateHistogram<double>("chinamarket.scrape.page_time", "ms", "avg_page_time");
        SessionsAcquired = _meter.CreateCounter<long>("chinamarket.sessions.acquired", "session",
            "Sessões adquiridas; session_reuse_rate = reused / total por platform");
        SessionReleases = _meter.CreateCounter<long>("chinamarket.sessions.releases", "session",
            "Liberações de sessão por outcome");
        ProxyHealth = _meter.CreateHistogram<int>("chinamarket.proxy.health", "score",
            "Health score do proxy após report (0..100)");
        PurchaseStepDurationMs = _meter.CreateHistogram<double>("chinamarket.purchase.step_duration", "ms", "purchase_step_duration");
        PurchaseOutcomes = _meter.CreateCounter<long>("chinamarket.purchase.outcomes", "order");
        MatchVerdicts = _meter.CreateCounter<long>("chinamarket.match.verdicts", "verdict");
        LlmTokens = _meter.CreateCounter<long>("chinamarket.llm.tokens", "token");
    }

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}

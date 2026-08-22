using ChinaMarket.Core.Data;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Observability;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Scraping.Core;
using ChinaMarket.Scraping.Core.AntiBot.Captcha;
using ChinaMarket.Scraping.Core.Runs;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Consumers;
using ChinaMarket.Worker.Supplier.Pipeline;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using MassTransit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;

namespace ChinaMarket.Worker.Supplier;

/// <summary>
/// Composição completa do host do Worker.Supplier (spec 01-05, tarefa 5), extraída do
/// <c>Program.cs</c> para o <c>WorkerHostFactory</c> dos testes de integração (01-07) reusar a
/// MESMA configuração de produção, trocando só ConnectionStrings/fakes por cima.
/// </summary>
public static class WorkerStartup
{
    /// <summary>Registra todos os serviços do worker no <paramref name="builder"/>.</summary>
    public static void Configure(HostApplicationBuilder builder)
    {
        builder.Services.AddSerilog((sp, lc) => lc.ConfigureChinaMarketSerilog(builder.Configuration, sp, "ChinaMarket.Worker.Supplier"));
        builder.Services.AddChinaMarketTelemetry(builder.Configuration, "chinamarket-worker-supplier", isWeb: false);

        var pgCs = builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres ausente");
        builder.Services.AddChinaMarketData(pgCs);
        // Anel de chaves compartilhado com o Web (spec 01-02): decifra o storageState cifrado por qualquer processo.
        builder.Services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>();
        builder.Services.AddChinaMarketRedis(builder.Configuration);

        // Scraping (01-01) + sessões (01-02) + câmbio (00-08, price_brl do upsert)
        builder.Services.AddChinaMarketScraping(builder.Configuration);
        builder.Services.AddChinaMarketSessions(builder.Configuration);
        builder.Services.AddChinaMarketFx(builder.Configuration);
        builder.Services.AddSingleton(TimeProvider.System);

        // Runs (01-05): tracker idempotente, quota diária e opções do pipeline
        builder.Services.Configure<QuotaOptions>(builder.Configuration.GetSection(QuotaOptions.Section));
        builder.Services.Configure<PipelineOptions>(builder.Configuration.GetSection(PipelineOptions.Section));
        builder.Services.AddSingleton<DailyQuota>();
        builder.Services.AddSingleton<ScrapeRunTracker>();

        // Rakumart (01-03)
        builder.Services.Configure<RakumartOptions>(builder.Configuration.GetSection(RakumartOptions.Section));
        builder.Services.AddSingleton<RakumartParser>();
        builder.Services.AddSingleton<IRakumartScraper, RakumartScraper>();

        // AliExpress (01-04): locale BRL fixado, JSON embutido, ships-from e slider CAPTCHA
        builder.Services.Configure<AliExpressOptions>(builder.Configuration.GetSection(AliExpressOptions.Section));
        builder.Services.Configure<CaptchaOptions>(builder.Configuration.GetSection(CaptchaOptions.Section));
        builder.Services.AddSingleton<AliExpressParser>();
        builder.Services.AddSingleton<IAliExpressScraper, AliExpressScraper>();
        builder.Services.AddSingleton<SliderCaptchaHandler>();
        builder.Services.AddSingleton<ICaptchaSolver, NoopCaptchaSolver>();
        builder.Services.AddSingleton<ICaptchaSolver, HumanQueueCaptchaSolver>();

        // Pipeline (01-05)
        builder.Services.AddScoped<SupplierUpsertService>();
        builder.Services.AddScoped<SupplierPipeline>();
        builder.Services.AddSingleton<ScraperResolver>();

        builder.Services.AddChinaMarketMassTransit(builder.Configuration, x =>
        {
            x.AddConsumer<SupplierScrapeConsumer, SupplierScrapeConsumerDefinition>();
        });

        // SIGTERM: tempo para o run cancelar + ReleaseAsync/FinishAsync persistirem (critério 8;
        // docker-compose worker-supplier com stop_grace_period compatível)
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(90));

        // Health sem HTTP (spec 00-07): o MassTransit acrescenta o check do bus; o publisher loga a cada 60 s
        builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
        builder.Services.Configure<HealthCheckPublisherOptions>(o =>
        {
            o.Delay = TimeSpan.FromSeconds(10);
            o.Period = TimeSpan.FromSeconds(60);
        });
        builder.Services.AddSingleton<IHealthCheckPublisher, LoggingHealthCheckPublisher>();
    }
}

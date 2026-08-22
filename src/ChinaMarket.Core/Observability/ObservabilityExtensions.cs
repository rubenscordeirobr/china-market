using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

namespace ChinaMarket.Core.Observability;

/// <summary>
/// Ponto único de configuração de logs (Serilog → console + Seq) e telemetria (OpenTelemetry
/// traces + métricas, exporter OTLP) para o Web e os três Workers (spec 00-07; arquitetura §5.3/§7).
/// </summary>
public static class ObservabilityExtensions
{
    /// <summary>
    /// Configuração Serilog padronizada: lê <c>Serilog:*</c> da configuração, aplica overrides de nível,
    /// enriquece com <c>Application</c>/<c>MachineName</c>/<c>EnvironmentName</c> e garante sinks
    /// Console + Seq quando a configuração não define os seus.
    /// </summary>
    /// <remarks>
    /// Os sinks de código só entram quando <c>Serilog:WriteTo</c> está ausente da configuração:
    /// os <c>appsettings</c> versionados (specs 00-04/00-06) já declaram Console + Seq, e o
    /// docker-compose sobrescreve a URL do Seq via <c>Serilog__WriteTo__1__Args__serverUrl</c> —
    /// adicionar os sinks de novo aqui duplicaria cada evento no console e no Seq.
    /// </remarks>
    /// <param name="lc">Configuração do logger em construção.</param>
    /// <param name="cfg">Configuração raiz (appsettings + user-secrets/env).</param>
    /// <param name="services">Provider do host (<c>ReadFrom.Services</c>: enrichers/sinks registrados no DI).</param>
    /// <param name="appName">Valor da propriedade <c>Application</c> (ex.: <c>ChinaMarket.Web</c>).</param>
    public static LoggerConfiguration ConfigureChinaMarketSerilog(this LoggerConfiguration lc, IConfiguration cfg,
        IServiceProvider services, string appName)
    {
        lc.ReadFrom.Configuration(cfg)
          .ReadFrom.Services(services)
          .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
          .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Warning)
          .MinimumLevel.Override("MassTransit", LogEventLevel.Information)
          .Enrich.FromLogContext()
          .Enrich.WithMachineName()
          .Enrich.WithEnvironmentName()
          .Enrich.WithProperty("Application", appName);

        if (!cfg.GetSection("Serilog:WriteTo").Exists())
        {
            lc.WriteTo.Console(
                  outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}",
                  formatProvider: CultureInfo.InvariantCulture)
              .WriteTo.Seq(cfg["Seq:ServerUrl"] ?? "http://localhost:5341", apiKey: cfg["Seq:ApiKey"],
                  formatProvider: CultureInfo.InvariantCulture);
        }

        return lc;
    }

    /// <summary>
    /// Registra <see cref="ChinaMarketMetrics"/> e o OpenTelemetry (traces + métricas) com sources
    /// <c>ChinaMarket</c>/<c>MassTransit</c>, instrumentação de HttpClient/Npgsql/runtime e exporter
    /// OTLP quando <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> está definido (no compose aponta para o Seq).
    /// </summary>
    /// <remarks>
    /// A instrumentação AspNetCore não pode viver no Core: o pacote
    /// <c>OpenTelemetry.Instrumentation.AspNetCore</c> carrega <c>FrameworkReference
    /// Microsoft.AspNetCore.App</c>, que fluiria do Core para os Workers. O Web injeta esse ramo pelos
    /// callbacks <paramref name="configureWebTracing"/>/<paramref name="configureWebMetrics"/>
    /// (aplicados apenas quando <paramref name="isWeb"/> é <see langword="true"/>).
    /// </remarks>
    /// <param name="services">Coleção de serviços do host.</param>
    /// <param name="cfg">Configuração raiz (appsettings + user-secrets/env).</param>
    /// <param name="serviceName">Nome OTel do serviço (ex.: <c>chinamarket-web</c>).</param>
    /// <param name="isWeb"><see langword="true"/> no Web (aplica os callbacks AspNetCore).</param>
    /// <param name="configureWebTracing">Ramo AspNetCore do tracing, fornecido pelo Web.</param>
    /// <param name="configureWebMetrics">Ramo AspNetCore das métricas, fornecido pelo Web.</param>
    public static IServiceCollection AddChinaMarketTelemetry(this IServiceCollection services, IConfiguration cfg,
        string serviceName, bool isWeb,
        Action<TracerProviderBuilder>? configureWebTracing = null,
        Action<MeterProviderBuilder>? configureWebMetrics = null)
    {
        services.AddSingleton<ChinaMarketMetrics>();
        var otlp = cfg["OTEL_EXPORTER_OTLP_ENDPOINT"];

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: typeof(ChinaMarketMetrics).Assembly.GetName().Version?.ToString())
                                     .AddAttributes([new("deployment.environment", cfg["ASPNETCORE_ENVIRONMENT"] ?? cfg["DOTNET_ENVIRONMENT"] ?? "Development")]))
            .WithTracing(t =>
            {
                t.AddSource(ChinaMarketActivitySource.Name)
                 .AddSource("MassTransit")
                 .AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = m => !m.RequestUri!.Host.Contains("seq", StringComparison.Ordinal))
                 .AddNpgsql();
                if (isWeb)
                    configureWebTracing?.Invoke(t);
                if (otlp is not null)
                    t.AddOtlpExporter();
            })
            .WithMetrics(m =>
            {
                m.AddMeter(ChinaMarketMetrics.MeterName)
                 .AddMeter("MassTransit")
                 .AddRuntimeInstrumentation()
                 .AddHttpClientInstrumentation();
                if (isWeb)
                    configureWebMetrics?.Invoke(m);
                if (otlp is not null)
                    m.AddOtlpExporter();
            });
        return services;
    }
}

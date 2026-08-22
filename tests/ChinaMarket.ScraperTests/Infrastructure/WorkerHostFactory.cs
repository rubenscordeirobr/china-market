using System.Globalization;
using ChinaMarket.Worker.Supplier;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ChinaMarket.ScraperTests.Infrastructure;

/// <summary>
/// Monta o host do Worker.Supplier com a MESMA composição de produção
/// (<see cref="WorkerStartup.Configure"/>, extraída no 01-05) apontando para os containers de teste,
/// e deixa o teste substituir serviços por fakes (scraper/sessões/câmbio) por cima.
/// </summary>
public static class WorkerHostFactory
{
    /// <summary>Cria o host (não iniciado) com ConnectionStrings dos containers e quota/janela relaxadas.</summary>
    /// <param name="postgres">Connection string do Postgres (Testcontainers).</param>
    /// <param name="rabbit">Connection string AMQP (<c>amqp://user:pass@host:port/</c>).</param>
    /// <param name="redis">Connection string do Redis.</param>
    /// <param name="overrides">Substituições de serviços aplicadas DEPOIS da composição real.</param>
    public static IHost Create(string postgres, string rabbit, string redis, Action<IServiceCollection>? overrides = null)
    {
        var amqp = new Uri(rabbit);
        var userInfo = amqp.UserInfo.Split(':', 2);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = postgres,
            ["ConnectionStrings:Redis"] = redis,
            ["RabbitMq:Host"] = amqp.Host,
            ["RabbitMq:Port"] = amqp.Port.ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:VirtualHost"] = "/",
            ["RabbitMq:Username"] = Uri.UnescapeDataString(userInfo[0]),
            ["RabbitMq:Password"] = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
            // Sem Seq nos testes: com Serilog:WriteTo presente, os sinks default (Console+Seq) não entram
            ["Serilog:MinimumLevel:Default"] = "Warning",
            ["Serilog:WriteTo:0:Name"] = "Console",
            // Janela horária 0–24: o teste roda a qualquer hora (produção usa 6–23 BRT)
            ["Quota:AllowedWindowLocal:StartHour"] = "0",
            ["Quota:AllowedWindowLocal:EndHour"] = "24",
        });

        WorkerStartup.Configure(builder);

        // Só nos testes: StartAsync espera o bus + receive endpoints prontos (default do MassTransit é
        // NÃO esperar) — sem isso a 1ª mensagem publicada pode chegar ao exchange antes do bind da
        // fila scrape.supplier existir e ser descartada (flake observado no 01-07).
        builder.Services.Configure<MassTransitHostOptions>(o =>
        {
            o.WaitUntilStarted = true;
            o.StartTimeout = TimeSpan.FromSeconds(60);
        });

        overrides?.Invoke(builder.Services);
        return builder.Build();
    }
}

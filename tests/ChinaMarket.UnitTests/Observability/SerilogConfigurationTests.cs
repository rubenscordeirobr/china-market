using ChinaMarket.Core.Observability;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace ChinaMarket.UnitTests.Observability;

/// <summary>
/// <c>ConfigureChinaMarketSerilog</c> (spec 00-07): configuração vazia não lança, cai nos sinks
/// padrão (Console + Seq) e enriquece com <c>Application</c>/<c>MachineName</c>/<c>EnvironmentName</c>.
/// </summary>
[Trait("Category", "Ops")]
public sealed class SerilogConfigurationTests
{
    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent)
        {
            lock (Events)
                Events.Add(logEvent);
        }
    }

    [Fact]
    public void Configuracao_vazia_nao_lanca_e_escreve_no_sink_console()
    {
        var cfg = new ConfigurationBuilder().Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        var marker = $"serilog-test-{Guid.NewGuid():N}";

        var original = Console.Out;
        using var writer = new StringWriter();
        try
        {
            Console.SetOut(TextWriter.Synchronized(writer));
            using var logger = new LoggerConfiguration()
                .ConfigureChinaMarketSerilog(cfg, services, "ChinaMarket.Tests")
                .CreateLogger();
            logger.Information("Evento {Marker}", marker);
        }
        finally
        {
            Console.SetOut(original);
        }

        writer.ToString().Should().Contain(marker, "sem Serilog:WriteTo na configuração, o sink Console padrão deve entrar");
    }

    [Fact]
    public void Enriquece_com_application_machinename_e_environmentname()
    {
        var cfg = new ConfigurationBuilder().Build();
        var sink = new CollectingSink();
        using var services = new ServiceCollection().AddSingleton<ILogEventSink>(sink).BuildServiceProvider();

        using (var logger = new LoggerConfiguration()
            .ConfigureChinaMarketSerilog(cfg, services, "ChinaMarket.Tests")
            .CreateLogger())
        {
            logger.Information("Evento enriquecido");
        }

        sink.Events.Should().ContainSingle();
        var ev = sink.Events[0];
        ev.Properties["Application"].ToString().Should().Contain("ChinaMarket.Tests");
        ev.Properties.Should().ContainKey("MachineName");
        ev.Properties.Should().ContainKey("EnvironmentName");
    }

    [Fact]
    public void Com_writeto_na_configuracao_nao_duplica_sinks_de_codigo()
    {
        // Espelha os appsettings versionados: WriteTo definido na configuração → nada de Console/Seq de código.
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Serilog:WriteTo:0:Name"] = "Console",
        }).Build();
        using var services = new ServiceCollection().BuildServiceProvider();
        var marker = $"serilog-test-{Guid.NewGuid():N}";

        var original = Console.Out;
        using var writer = new StringWriter();
        try
        {
            Console.SetOut(TextWriter.Synchronized(writer));
            using var logger = new LoggerConfiguration()
                .ConfigureChinaMarketSerilog(cfg, services, "ChinaMarket.Tests")
                .CreateLogger();
            logger.Information("Evento {Marker}", marker);
        }
        finally
        {
            Console.SetOut(original);
        }

        // Uma única ocorrência: só o sink do ReadFrom.Configuration escreveu (sem duplicação).
        var occurrences = writer.ToString().Split(marker).Length - 1;
        occurrences.Should().Be(1);
    }
}

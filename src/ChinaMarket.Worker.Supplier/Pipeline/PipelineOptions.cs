namespace ChinaMarket.Worker.Supplier.Pipeline;

/// <summary>Opções do pipeline de coleta (seção <c>Pipeline</c> do appsettings — spec 01-05).</summary>
public sealed class PipelineOptions
{
    /// <summary>Nome da seção de configuração.</summary>
    public const string Section = "Pipeline";

    /// <summary>Páginas de busca por keyword quando a mensagem não traz <c>MaxPages</c>.</summary>
    public int DefaultMaxPages { get; init; } = 5;

    /// <summary>Itens por run quando a mensagem não traz <c>MaxItems</c>.</summary>
    public int DefaultMaxItems { get; init; } = 500;

    /// <summary>
    /// Duração máxima de um run. 25 min (e não os 45 min do default de <c>ScrapeLimits</c>):
    /// com prefetch 1 o ack só acontece no fim do run, e o <c>consumer_timeout</c> padrão do
    /// RabbitMQ (30 min) fecharia o canal de um run mais longo — preferimos runs menores por
    /// categoria a mexer no broker (riscos do spec 01-05).
    /// </summary>
    public TimeSpan MaxRunDuration { get; init; } = TimeSpan.FromMinutes(25);
}

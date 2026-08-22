using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>
/// Papel da varredura pedida — decide qual worker processa a mensagem (fan-out de 00-06: as duas
/// filas de scrape recebem o mesmo tipo; cada consumer descarta o <c>Kind</c> que não é seu).
/// </summary>
public enum ScrapeKind
{
    /// <summary>Fornecedor (Rakumart/AliExpress) — fila <c>scrape.supplier</c>.</summary>
    Supplier,

    /// <summary>Marketplace (Mercado Livre/Shopee) — fila <c>scrape.marketplace</c>.</summary>
    Marketplace,
}

/// <summary>Marker dos comandos de varredura (spec 01-05; tipos distintos poderão herdar daqui em 02-04).</summary>
public interface IScrapeRequested
{
    /// <summary>Id do <c>scrape_run</c> criado <b>antes</b> da publicação (0 = mensagem legada, ignorada).</summary>
    public long ScrapeRunId { get; }

    /// <summary>Worker de destino (roteamento do fan-out).</summary>
    public ScrapeKind Kind { get; }

    /// <summary>Plataforma alvo.</summary>
    public PlatformCode Platform { get; }
}

/// <summary>Comando: executar uma varredura. Publicado pelo Hangfire (00-08) ou pela tela de Operações.</summary>
/// <param name="ScrapeJobId">Id do <c>scrape_job</c> agendado; 0 quando disparado manualmente (smoke test).</param>
/// <param name="Platform">Plataforma alvo — define qual worker processa (fan-out; o outro descarta).</param>
/// <param name="JobType">Tipo da varredura (catálogo, busca ou smoke test).</param>
/// <param name="CategoryId">Categoria alvo, quando a varredura é por categoria.</param>
/// <param name="Keywords">Palavras-chave da busca (vazio em varredura de catálogo).</param>
/// <param name="CorrelationId">Correlação ponta a ponta (logs e <c>scrape_run</c>).</param>
/// <param name="RequestedAt">Instante da publicação do comando.</param>
/// <param name="ScrapeRunId">Id do <c>scrape_run</c> <c>Pending</c> criado pelo publicador (01-05). Campo novo
/// no fim com default 0: mensagens em trânsito no formato antigo desserializam com 0 e são ignoradas com warning.</param>
/// <param name="Kind">Worker de destino (<see cref="ScrapeKind"/>); também vai no header <c>scrape-kind</c>.</param>
/// <param name="MaxPages">Override de páginas por keyword (<c>params.maxPages</c> do job); nulo = default do worker.</param>
/// <param name="MaxItems">Override de itens por run (<c>params.maxItems</c> do job); nulo = default do worker.</param>
public sealed record ScrapeRequested(
    int ScrapeJobId,
    PlatformCode Platform,
    ScrapeJobType JobType,
    int? CategoryId,
    IReadOnlyList<string> Keywords,
    Guid CorrelationId,
    DateTimeOffset RequestedAt,
    long ScrapeRunId = 0,
    ScrapeKind Kind = ScrapeKind.Supplier,
    int? MaxPages = null,
    int? MaxItems = null) : IScrapeRequested;

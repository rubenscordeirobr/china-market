using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using Hangfire;
using Hangfire.Storage;

namespace ChinaMarket.Web.Services;

/// <summary>Linha da tabela de jobs recorrentes da tela de Operações (instantes em UTC).</summary>
/// <param name="Id">Id do job recorrente (ex.: <c>fx-rate-refresh</c>).</param>
/// <param name="Cron">Expressão cron avaliada em America/Sao_Paulo.</param>
/// <param name="Queue">Fila do Hangfire (<c>critical</c>/<c>default</c>).</param>
/// <param name="LastExecution">Última execução (UTC), se houver.</param>
/// <param name="LastJobState">Estado da última execução (<c>Succeeded</c>/<c>Failed</c>…).</param>
/// <param name="NextExecution">Próxima execução agendada (UTC).</param>
public sealed record RecurringJobRow(
    string Id,
    string? Cron,
    string? Queue,
    DateTimeOffset? LastExecution,
    string? LastJobState,
    DateTimeOffset? NextExecution);

/// <summary>Chip de cotação da tela de Operações; <see cref="Available"/> falso = "sem cotação".</summary>
/// <param name="Pair">Par cambial exibido.</param>
/// <param name="Rate">Taxa moeda→BRL, quando disponível.</param>
/// <param name="CapturedAt">Instante de captura, quando disponível.</param>
/// <param name="Available">Falso quando <see cref="FxRateUnavailableException"/> foi lançada.</param>
public sealed record FxRateChipDto(string Pair, decimal? Rate, DateTimeOffset? CapturedAt, bool Available);

/// <summary>
/// Serviço de aplicação da tela de Operações (spec 00-08 §8): lista os jobs recorrentes do Hangfire,
/// dispara "Executar agora" e lê a cotação atual. Componentes .razor nunca tocam
/// <c>JobStorage</c>/<c>AppDbContext</c> diretamente — sempre via serviços (CLAUDE.md).
/// </summary>
public sealed class OpsJobsService(JobStorage storage, IRecurringJobManager recurringJobs, IFxRateProvider fx)
{
    /// <summary>Lê os jobs recorrentes registrados no storage do Hangfire.</summary>
    public IReadOnlyList<RecurringJobRow> GetRecurringJobs()
    {
        using var connection = storage.GetConnection();
        return [.. connection.GetRecurringJobs()
            .Select(j => new RecurringJobRow(
                j.Id,
                j.Cron,
                j.Queue,
                j.LastExecution is { } last ? new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc)) : null,
                j.LastJobState,
                j.NextExecution is { } next ? new DateTimeOffset(DateTime.SpecifyKind(next, DateTimeKind.Utc)) : null))
            .OrderBy(j => j.Id, StringComparer.Ordinal)];
    }

    /// <summary>Enfileira uma execução imediata do job recorrente (<c>RecurringJob.Trigger</c>).</summary>
    public void TriggerNow(string recurringJobId) => recurringJobs.Trigger(recurringJobId);

    /// <summary>
    /// Última cotação USD e CNY via <see cref="IFxRateProvider"/> (cache Redis → banco);
    /// <see cref="FxRateUnavailableException"/> vira chip indisponível, nunca erro na tela.
    /// </summary>
    public async Task<IReadOnlyList<FxRateChipDto>> GetFxChipsAsync(CancellationToken ct = default)
    {
        var chips = new List<FxRateChipDto>(2);
        foreach (var (currency, fallbackPair) in new[] { (Currency.USD, FxPair.USDBRL), (Currency.CNY, FxPair.CNYBRL) })
        {
            try
            {
                var snapshot = await fx.GetAsync(currency, ct);
                chips.Add(new FxRateChipDto(snapshot.Pair.ToString(), snapshot.Rate, snapshot.CapturedAt, Available: true));
            }
            catch (FxRateUnavailableException)
            {
                chips.Add(new FxRateChipDto(fallbackPair.ToString(), null, null, Available: false));
            }
        }
        return chips;
    }
}

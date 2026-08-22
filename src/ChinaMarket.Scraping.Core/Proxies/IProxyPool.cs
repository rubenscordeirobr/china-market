using ChinaMarket.Core.Entities;
using ChinaMarket.Scraping.Core.Sessions;

namespace ChinaMarket.Scraping.Core.Proxies;

/// <summary>Linha de saúde de um proxy para a tela de Operações (§ fora de escopo aqui, só leitura).</summary>
/// <param name="Id">Id do proxy.</param>
/// <param name="Host">Host.</param>
/// <param name="Port">Porta.</param>
/// <param name="Country">País ISO alpha-2.</param>
/// <param name="HealthScore">Score atual (0..100).</param>
/// <param name="BannedUntil">Fim da quarentena, quando houver.</param>
/// <param name="LastUsedAt">Último lease.</param>
public sealed record ProxyHealthRow(int Id, string Host, int Port, string Country, int HealthScore, DateTimeOffset? BannedUntil, DateTimeOffset? LastUsedAt);

/// <summary>Empresta proxies do pool com lock sticky e ajusta a saúde conforme o desfecho.</summary>
public interface IProxyPool
{
    /// <summary>Melhor <c>health_score</c> não banido (round-robin por <c>last_used_at</c>), com lock Redis.</summary>
    public Task<Proxy?> LeaseAsync(string? country, CancellationToken ct);

    /// <summary>Ajusta <c>health_score</c>/<c>banned_until</c> e libera o lock do proxy.</summary>
    public Task ReportAsync(int proxyId, SessionOutcome outcome, CancellationToken ct);

    /// <summary>Foto atual da saúde de todos os proxies (para Operações).</summary>
    public Task<IReadOnlyList<ProxyHealthRow>> SnapshotAsync(CancellationToken ct);
}

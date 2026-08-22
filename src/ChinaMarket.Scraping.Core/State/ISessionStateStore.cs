namespace ChinaMarket.Scraping.Core.State;

/// <summary>
/// Persistência do <c>storageState</c> do Playwright, sempre cifrado no banco via Data Protection
/// (§4.3). Fora do banco o JSON só existe em memória, dentro do context.
/// </summary>
public interface ISessionStateStore
{
    /// <summary>Devolve o JSON do storageState em claro, ou <c>null</c> se ausente/indecifrável.</summary>
    public Task<string?> LoadAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Cifra e grava o storageState da sessão.</summary>
    public Task SaveAsync(Guid sessionId, string storageStateJson, CancellationToken ct);
}

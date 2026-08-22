using ChinaMarket.Core.Enums;

namespace ChinaMarket.Scraping.Core.Fingerprints;

/// <summary>Fonte dos perfis de fingerprint (<c>profiles.pt-BR.json</c>).</summary>
public interface IFingerprintStore
{
    /// <summary>
    /// Escolhe um perfil coerente. Com <paramref name="accountId"/> é determinístico (a mesma conta
    /// sempre no mesmo "computador"); anônimo → aleatório (fixado por sessão em <c>bot_session</c>).
    /// </summary>
    public BrowserFingerprint Pick(PlatformCode platform, int? accountId);

    /// <summary>Busca um perfil pelo <see cref="BrowserFingerprint.Id"/>.</summary>
    public BrowserFingerprint GetById(string id);

    /// <summary>Todos os perfis carregados (para testes de coerência).</summary>
    public IReadOnlyList<BrowserFingerprint> All { get; }
}

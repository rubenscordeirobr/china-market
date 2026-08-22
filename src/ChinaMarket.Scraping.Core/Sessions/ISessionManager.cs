using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.Fingerprints;
using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>Motivo da sessão. <c>Purchase</c> sempre exige conta; <c>SmokeTest</c> é diagnóstico.</summary>
public enum SessionPurpose
{
    /// <summary>Coleta de dados (fornecedor/marketplace).</summary>
    Scrape,

    /// <summary>Fluxo de compra (conta obrigatória).</summary>
    Purchase,

    /// <summary>Diagnóstico/fumaça (abre 1 página).</summary>
    SmokeTest,
}

/// <summary>Desfecho de uma sessão liberada — guia score de proxy, cooldown e persistência de cookies.</summary>
public enum SessionOutcome
{
    /// <summary>Tudo certo.</summary>
    Ok,

    /// <summary>Bloqueio detectado (HardBlock/Captcha).</summary>
    Blocked,

    /// <summary>Sinais suspeitos, mas ainda utilizável.</summary>
    Suspicious,

    /// <summary>Erro de rede (timeout, proxy caiu).</summary>
    NetworkError,

    /// <summary>Sessão/cookies expirados no site (precisa novo login).</summary>
    SessionExpired,

    /// <summary>Cancelada pelo chamador (sem penalidade).</summary>
    Cancelled,
}

/// <summary>
/// Empresta e devolve identidades completas (conta + proxy + fingerprint + storageState) por
/// <c>(PlatformCode, SessionPurpose)</c>. Toda navegação passa por aqui (§5.3).
/// </summary>
public interface ISessionManager
{
    /// <summary>Adquire uma identidade pronta para uso; sempre libere via <see cref="ReleaseAsync"/> (try/finally).</summary>
    public Task<BotSessionLease> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct);

    /// <summary>Libera a identidade, persistindo cookies e aplicando score/cooldown conforme o desfecho.</summary>
    public Task ReleaseAsync(BotSessionLease lease, SessionOutcome outcome, CancellationToken ct);
}

/// <summary>
/// Identidade completa emprestada a um worker: (conta?, proxy?, fingerprint, context). Descartar
/// SEMPRE via <see cref="ISessionManager.ReleaseAsync"/> (try/finally); o <see cref="DisposeAsync"/>
/// é só a rede de segurança que fecha o context se o chamador esquecer.
/// </summary>
public sealed class BotSessionLease : IAsyncDisposable
{
    /// <summary>Id da <c>bot_session</c>.</summary>
    public required Guid SessionId { get; init; }

    /// <summary>Plataforma da sessão.</summary>
    public required PlatformCode Platform { get; init; }

    /// <summary>Conta associada (nulo em sessão anônima).</summary>
    public int? PlatformAccountId { get; init; }

    /// <summary>Proxy sticky (nulo quando a política não exige proxy).</summary>
    public int? ProxyId { get; init; }

    /// <summary>Fingerprint da identidade.</summary>
    public required BrowserFingerprint Fingerprint { get; init; }

    /// <summary>Context Playwright pronto (locale/timezone/proxy/stealth aplicados).</summary>
    public required IBrowserContext Context { get; init; }

    /// <summary>Valor de <c>requests_count</c> no momento do acquire (base do contador).</summary>
    public int RequestsAtAcquire { get; init; }

    /// <summary>Requisições feitas durante o lease (incrementadas por <c>PageVisit</c>).</summary>
    public int RequestsDelta => _requestsDelta;

    private int _requestsDelta;

    /// <summary>Momento do acquire.</summary>
    public DateTimeOffset AcquiredAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Callback de fechamento do context (setado pelo SessionManager).</summary>
    internal Func<ValueTask>? OnDispose { get; set; }

    /// <summary>Incrementa (thread-safe) o contador de requisições do lease. Chamado por <c>PageVisit</c>.</summary>
    public int IncrementRequests() => Interlocked.Increment(ref _requestsDelta);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => OnDispose?.Invoke() ?? ValueTask.CompletedTask;
}

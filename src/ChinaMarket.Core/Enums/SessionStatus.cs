namespace ChinaMarket.Core.Enums;

/// <summary>Status de uma sessão de bot (<c>bot_session</c>). Persistido como texto.</summary>
public enum SessionStatus
{
    /// <summary>Sessão válida e utilizável.</summary>
    Active,

    /// <summary>Sessão expirada (cookies/storage state vencidos).</summary>
    Expired,

    /// <summary>Sessão banida pelo site (bloqueio detectado).</summary>
    Banned,
}

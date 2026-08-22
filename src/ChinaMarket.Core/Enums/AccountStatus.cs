namespace ChinaMarket.Core.Enums;

/// <summary>Status de uma conta de plataforma usada pelo bot (<c>platform_account</c>). Persistido como texto.</summary>
public enum AccountStatus
{
    /// <summary>Conta operacional.</summary>
    Active,

    /// <summary>Conta bloqueada pela plataforma.</summary>
    Locked,

    /// <summary>Conta precisa de novo login manual/assistido.</summary>
    NeedsLogin,
}

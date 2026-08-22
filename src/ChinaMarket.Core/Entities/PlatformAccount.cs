using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Conta usada pelo bot em uma plataforma (credenciais cifradas). Tabela <c>platform_account</c>.</summary>
public sealed class PlatformAccount
{
    public int Id { get; set; }
    public short PlatformId { get; set; }
    public string LoginEncrypted { get; set; } = null!;

    /// <summary>Referência ao segredo no cofre (ex.: Key Vault) — nunca a senha em si.</summary>
    public string SecretRef { get; set; } = null!;

    public AccountStatus Status { get; set; } = AccountStatus.NeedsLogin;
    public DateTimeOffset? LastLoginOk { get; set; }

    public Platform Platform { get; set; } = null!;
    public ICollection<BotSession> Sessions { get; set; } = [];
}

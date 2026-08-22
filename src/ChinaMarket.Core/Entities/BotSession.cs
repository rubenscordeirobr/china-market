using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Sessão Playwright persistida (conta + proxy + fingerprint). Tabela <c>bot_session</c>.</summary>
public sealed class BotSession
{
    public Guid Id { get; set; }

    /// <summary>Plataforma da sessão — permite sessões anônimas (sem conta) por site.</summary>
    public PlatformCode Platform { get; set; }

    /// <summary>Conta associada; nulo em sessões anônimas de scraping.</summary>
    public int? PlatformAccountId { get; set; }
    public int? ProxyId { get; set; }

    /// <summary>Storage state do Playwright cifrado — texto opaco, não <c>jsonb</c>.</summary>
    public string? StorageStateEncrypted { get; set; }

    public JsonDocument Fingerprint { get; set; } = JsonDocument.Parse("{}");
    public SessionStatus Status { get; set; } = SessionStatus.Active;
    public int RequestsCount { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    public PlatformAccount? Account { get; set; }
    public Proxy? Proxy { get; set; }
}

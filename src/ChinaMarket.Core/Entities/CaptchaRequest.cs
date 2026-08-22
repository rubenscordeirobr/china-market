using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>
/// Pedido de resolução humana de CAPTCHA (fila humana, arquitetura §5.1 L5). Criado pelo
/// <c>HumanQueueCaptchaSolver</c> quando um desafio (ex.: slider do AliExpress) aparece e nenhum
/// solver de API resolve; a UI que exibe screenshot + VNC chega nas fases 05/06.
/// Tabela <c>captcha_request</c>.
/// </summary>
public sealed class CaptchaRequest
{
    public Guid Id { get; set; }

    /// <summary>Plataforma onde o desafio apareceu.</summary>
    public PlatformCode Platform { get; set; }

    /// <summary>Tipo do desafio (ex.: <c>slider</c>, <c>image</c>).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>URL da página onde o desafio apareceu.</summary>
    public string PageUrl { get; set; } = string.Empty;

    /// <summary>Caminho do screenshot gravado no TraceDir (mostrado na UI da fila humana).</summary>
    public string? ScreenshotPath { get; set; }

    public CaptchaStatus Status { get; set; } = CaptchaStatus.Pending;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Instante em que o desafio foi resolvido; nulo enquanto pendente/expirado.</summary>
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>Usuário (<c>app_user</c>) que resolveu; nulo quando resolvido fora da UI (browser headed em dev).</summary>
    public Guid? ResolvedBy { get; set; }
}

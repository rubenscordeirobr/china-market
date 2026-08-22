namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>Comando: usuário reaprovou após <c>PriceChanged</c> ou resolveu CAPTCHA.</summary>
/// <param name="OrderId">Id do <c>purchase_order</c> retomado.</param>
/// <param name="HumanInput">Entrada humana opcional (ex.: token de CAPTCHA resolvido).</param>
/// <param name="At">Instante da retomada.</param>
public sealed record PurchaseResumed(Guid OrderId, string? HumanInput, DateTimeOffset At);

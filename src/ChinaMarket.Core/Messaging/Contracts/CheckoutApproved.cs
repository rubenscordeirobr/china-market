namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>Comando: usuário aprovou o carrinho; worker avança até antes do pagamento.</summary>
/// <param name="OrderId">Id do <c>purchase_order</c> aprovado.</param>
/// <param name="ApprovedBy">Id do usuário que aprovou (primeira parada humana).</param>
/// <param name="ApprovedAt">Instante da aprovação.</param>
public sealed record CheckoutApproved(Guid OrderId, Guid ApprovedBy, DateTimeOffset ApprovedAt);

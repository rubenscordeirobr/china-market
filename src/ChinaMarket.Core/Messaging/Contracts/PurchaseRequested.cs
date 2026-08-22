using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>Comando: iniciar o pipeline de compra de um pedido já persistido.</summary>
/// <param name="OrderId">Id do <c>purchase_order</c> criado pelo usuário.</param>
/// <param name="Platform">Fornecedor onde a compra será executada.</param>
/// <param name="RequestedAt">Instante da publicação do comando.</param>
public sealed record PurchaseRequested(Guid OrderId, PlatformCode Platform, DateTimeOffset RequestedAt);

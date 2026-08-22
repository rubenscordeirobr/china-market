using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Messaging.Contracts;

/// <summary>
/// Evento de progresso do pipeline de compra (Redis Pub/Sub <c>orders:progress</c> → SignalR
/// <c>OrderHub</c>, grupo <c>order:{id}</c>). Espelha um <c>purchase_event</c> persistido.
/// </summary>
/// <param name="OrderId">Id do <c>purchase_order</c>.</param>
/// <param name="Step">Passo do pipeline (ex.: <c>AddedToCart</c>).</param>
/// <param name="Status">Severidade do passo (Ok/Warn/Error).</param>
/// <param name="OrderStatus">Estado corrente da máquina de estados do pedido.</param>
/// <param name="Message">Detalhe legível opcional.</param>
/// <param name="ScreenshotUrl">Evidência capturada pelo bot, quando houver.</param>
/// <param name="OccurredAt">Instante do passo.</param>
public sealed record OrderStepChanged(
    Guid OrderId, PurchaseStep Step, EventStatus Status, OrderStatus OrderStatus,
    string? Message, string? ScreenshotUrl, DateTimeOffset OccurredAt);

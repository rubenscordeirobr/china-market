using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Evento de progresso do pipeline de compra (timeline do pedido). Tabela <c>purchase_event</c>.</summary>
public sealed class PurchaseEvent
{
    public long Id { get; set; }
    public Guid PurchaseOrderId { get; set; }
    public PurchaseStep Step { get; set; }
    public EventStatus Status { get; set; }
    public string? Message { get; set; }
    public string? ScreenshotUrl { get; set; }
    public JsonDocument? Payload { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;

    public PurchaseOrder Order { get; set; } = null!;
}

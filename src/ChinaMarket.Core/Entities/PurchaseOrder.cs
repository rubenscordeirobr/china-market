using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

/// <summary>Pedido de compra disparado a partir de uma oportunidade (arquitetura §4). Tabela <c>purchase_order</c>.</summary>
public sealed class PurchaseOrder
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public long OpportunityId { get; set; }
    public short PlatformId { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.Created;
    public int RequestedQty { get; set; }
    public decimal EstTotalBrl { get; set; }
    public decimal FxRateLocked { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public uint RowVersion { get; set; }            // xmin — lock otimista (§4.1 "lock otimista")

    public AppUser User { get; set; } = null!;
    public Opportunity Opportunity { get; set; } = null!;
    public Platform Platform { get; set; } = null!;
    public ICollection<PurchaseOrderItem> Items { get; set; } = [];
    public ICollection<PurchaseEvent> Events { get; set; } = [];
}

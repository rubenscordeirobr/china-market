using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace ChinaMarket.Web.Hubs;

/// <summary>Hub de progresso de pedidos: clientes assinam o grupo <c>order:{id}</c> (arquitetura §6).</summary>
[Authorize]
public sealed class OrderHub : Hub
{
    /// <summary>Nome do grupo SignalR de um pedido.</summary>
    public static string Group(Guid orderId) => $"order:{orderId}";

    /// <summary>Entra no grupo do pedido para receber <c>OrderStepChanged</c>.</summary>
    public Task Subscribe(Guid orderId) => Groups.AddToGroupAsync(Context.ConnectionId, Group(orderId));

    /// <summary>Sai do grupo do pedido.</summary>
    public Task Unsubscribe(Guid orderId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(orderId));
}

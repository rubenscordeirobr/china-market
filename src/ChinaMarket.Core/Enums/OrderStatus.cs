namespace ChinaMarket.Core.Enums;

/// <summary>Estados da máquina de estados do pedido de compra (arquitetura §4.2). Persistido como texto.</summary>
public enum OrderStatus
{
    /// <summary>Pedido criado pelo usuário; ainda não enfileirado.</summary>
    Created,

    /// <summary>Comando publicado na fila <c>purchase</c>.</summary>
    Queued,

    /// <summary>Purchase Worker executando o fluxo no site do fornecedor.</summary>
    Running,

    /// <summary>Aguardando intervenção humana (ex.: captcha, variação indisponível).</summary>
    AwaitingHuman,

    /// <summary>Preço divergiu além da tolerância; requer reaprovação.</summary>
    PriceChanged,

    /// <summary>Itens adicionados ao carrinho do fornecedor.</summary>
    AddedToCart,

    /// <summary>Checkout aprovado pelo usuário (primeira parada humana).</summary>
    CheckoutApproved,

    /// <summary>Aguardando pagamento manual — o bot nunca paga (segunda parada humana).</summary>
    AwaitingPayment,

    /// <summary>Fluxo concluído.</summary>
    Completed,

    /// <summary>Falha não recuperável.</summary>
    Failed,

    /// <summary>Cancelado pelo usuário.</summary>
    Cancelled,
}

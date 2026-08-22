namespace ChinaMarket.Core.Enums;

/// <summary>Passos registrados em <c>purchase_event.step</c> (arquitetura §2.2/§4). Persistido como texto.</summary>
public enum PurchaseStep
{
    /// <summary>Comando recebido e enfileirado.</summary>
    Queued,

    /// <summary>Sessão de bot (conta + proxy + fingerprint) adquirida.</summary>
    SessionAcquired,

    /// <summary>Login validado no fornecedor.</summary>
    LoggedIn,

    /// <summary>Página do produto aberta.</summary>
    ProductOpened,

    /// <summary>Variação (cor/modelo) selecionada.</summary>
    VariantSelected,

    /// <summary>Quantidade definida.</summary>
    QtySet,

    /// <summary>Produto adicionado ao carrinho.</summary>
    AddedToCart,

    /// <summary>Carrinho verificado (itens, quantidades e preços).</summary>
    CartVerified,

    /// <summary>Aguardando aprovação humana do checkout.</summary>
    AwaitingApproval,

    /// <summary>Checkout concluído até a fronteira do pagamento.</summary>
    CheckoutDone,

    /// <summary>Falha no passo corrente.</summary>
    Failed,
}

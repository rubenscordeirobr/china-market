namespace ChinaMarket.Core.Enums;

/// <summary>
/// Status de um match produto-fornecedor ↔ anúncio-marketplace.
/// Persistido como texto e protegido pelo CHECK <c>ck_product_match_status</c>:
/// ao adicionar um valor aqui, crie uma migration que altere o CHECK correspondente.
/// </summary>
public enum MatchStatus
{
    /// <summary>Aprovado automaticamente pelo funil (similaridade + LLM acima dos thresholds).</summary>
    Auto,

    /// <summary>Confirmado por revisão humana.</summary>
    Confirmed,

    /// <summary>Rejeitado por revisão humana.</summary>
    Rejected,

    /// <summary>Aguardando revisão humana.</summary>
    Review,
}

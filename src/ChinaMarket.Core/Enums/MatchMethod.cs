namespace ChinaMarket.Core.Enums;

/// <summary>Método que originou o match (arquitetura §3.2). Persistido como texto.</summary>
public enum MatchMethod
{
    /// <summary>Somente similaridade de embedding (cosseno).</summary>
    Embedding,

    /// <summary>Embedding + juiz LLM.</summary>
    EmbeddingLlm,

    /// <summary>Criado manualmente pelo usuário.</summary>
    Manual,
}

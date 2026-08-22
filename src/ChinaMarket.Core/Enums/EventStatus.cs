namespace ChinaMarket.Core.Enums;

/// <summary>Severidade de um <c>purchase_event</c>. Persistido como texto.</summary>
public enum EventStatus
{
    /// <summary>Passo concluído com sucesso.</summary>
    Ok,

    /// <summary>Passo concluído com alerta (ex.: preço levemente divergente).</summary>
    Warn,

    /// <summary>Passo falhou.</summary>
    Error,
}

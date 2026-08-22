namespace ChinaMarket.Core.Fx;

/// <summary>
/// Lançada quando não há cotação fresca (cache vazio e última linha do banco além de
/// <see cref="FxOptions.MaxStaleness"/>). Construtores padrão presentes por CA1032.
/// </summary>
public sealed class FxRateUnavailableException : Exception
{
    /// <summary>Cria a exceção sem mensagem.</summary>
    public FxRateUnavailableException()
    {
    }

    /// <summary>Cria a exceção com a mensagem informada.</summary>
    public FxRateUnavailableException(string message) : base(message)
    {
    }

    /// <summary>Cria a exceção com mensagem e causa interna.</summary>
    public FxRateUnavailableException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

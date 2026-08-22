namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// O site respondeu em moeda diferente da fixada (ex.: AliExpress em USD apesar do cookie
/// <c>aep_usuc_f</c> com <c>c_tp=BRL</c>). O run falha cedo, <b>antes</b> de emitir qualquer item —
/// preços na moeda errada poluiriam <c>price_history</c> e o cálculo de margem (§2.3).
/// </summary>
public sealed class LocaleMismatchException(string currency)
    : Exception($"Moeda inesperada '{currency}' — cookie de locale não pegou (esperado BRL)")
{
    /// <summary>Moeda detectada na resposta.</summary>
    public string Currency { get; } = currency;
}

namespace ChinaMarket.Scraping.Core.Resilience;

/// <summary>
/// Parse falhou (seletores desatualizados ou DOM inesperado). Conta em <c>items_failed</c>;
/// não derruba o run inteiro.
/// </summary>
public sealed class ParseException(string site, string page, string detail, string? htmlSnippet = null)
    : Exception($"Parse falhou em {site}/{page}: {detail}")
{
    /// <summary>Trecho do HTML que causou a falha (para diagnóstico).</summary>
    public string? HtmlSnippet { get; } = htmlSnippet;
}

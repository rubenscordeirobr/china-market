namespace ChinaMarket.Scraping.Core.Selectors;

/// <summary>
/// Definição de um seletor externo versionado. Precisa de <c>css</c> OU (<c>role</c>+<c>name</c>)
/// OU <c>text</c>; seletores absolutos são proibidos (§4.4).
/// </summary>
/// <param name="Css">Seletor CSS (preferir <c>data-*</c>).</param>
/// <param name="Role">ARIA role para <c>GetByRole</c> (com <paramref name="Name"/>).</param>
/// <param name="Name">Nome acessível usado com <paramref name="Role"/>.</param>
/// <param name="Text">Texto visível para <c>GetByText</c>.</param>
/// <param name="Attr">Atributo a extrair (ex.: <c>href</c>).</param>
/// <param name="Required">Se o seletor é obrigatório na página (SelectorProbe falha com count 0).</param>
/// <param name="Note">Observação (ex.: <c>HIPÓTESE — validar dia 1</c>).</param>
public sealed record SelectorDef(
    string? Css = null,
    string? Role = null,
    string? Name = null,
    string? Text = null,
    string? Attr = null,
    bool Required = true,
    string? Note = null);

/// <summary>Interceptação de XHR/JSON — preferida ao parse de DOM (§9).</summary>
/// <param name="UrlGlob">Glob de URL do request a interceptar.</param>
/// <param name="Required">Se a interceptação é obrigatória.</param>
/// <param name="JsonPath">Caminho no JSON de resposta (opcional).</param>
public sealed record InterceptDef(string UrlGlob, bool Required = false, string? JsonPath = null);

/// <summary>
/// JSON embutido na página (extensão do schema, spec 01-04): lista de caminhos JS globais
/// (ex.: <c>runParams.data</c>) tentados em ordem pelo <c>EmbeddedJsonExtractor</c>. Quando o site
/// renomeia o objeto global, o conserto é editar esta lista — não código.
/// </summary>
/// <param name="Globals">Caminhos a partir de <c>window</c>, na ordem de tentativa.</param>
/// <param name="Note">Observação (ex.: <c>HIPÓTESE — validar dia 1</c>).</param>
public sealed record EmbeddedDef(IReadOnlyList<string> Globals, string? Note = null);

/// <summary>Uma página do site: URL template + seletores + interceptação/JSON embutido opcionais.</summary>
/// <param name="Url">Template relativo (páginas <c>search</c> exigem <c>{keyword}</c> ou <c>{keywordSlug}</c>).</param>
/// <param name="Selectors">Seletores nomeados da página.</param>
/// <param name="Intercept">Interceptação de XHR/JSON (opcional).</param>
/// <param name="Embedded">Caminhos de JSON embutido em objeto global (opcional).</param>
public sealed record PageDef(
    string Url,
    IReadOnlyDictionary<string, SelectorDef> Selectors,
    InterceptDef? Intercept = null,
    EmbeddedDef? Embedded = null);

/// <summary>Conjunto de seletores de um site, carregado de <c>Selectors/{site}.selectors.json</c>.</summary>
/// <param name="Site">Identificador do site (ex.: <c>rakumart</c>).</param>
/// <param name="Version">Versão do arquivo (incrementada a cada ajuste de seletor).</param>
/// <param name="BaseUrl">URL base do site.</param>
/// <param name="Pages">Páginas conhecidas do site.</param>
public sealed record SelectorSet(
    string Site,
    string Version,
    string BaseUrl,
    IReadOnlyDictionary<string, PageDef> Pages)
{
    /// <summary>Obtém um seletor; lança <see cref="KeyNotFoundException"/> com <c>site.page.key</c>.</summary>
    public SelectorDef Get(string page, string key) =>
        Pages.TryGetValue(page, out var p) && p.Selectors.TryGetValue(key, out var s)
            ? s
            : throw new KeyNotFoundException($"Seletor {Site}.{page}.{key} não existe no JSON v{Version}");
}

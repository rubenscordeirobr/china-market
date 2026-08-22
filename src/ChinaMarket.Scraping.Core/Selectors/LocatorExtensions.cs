using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.Selectors;

/// <summary>
/// Resolve um <see cref="SelectorDef"/> para <see cref="ILocator"/> — Role/Text/Css, NUNCA XPath
/// (§4.4: "seletores por data-*/texto e getByRole, nunca XPath absoluto").
/// Este é o único lugar do projeto autorizado a chamar <c>IPage.Locator</c>.
/// </summary>
public static class LocatorExtensions
{
    /// <summary>Cria o locator conforme a precedência: role+name → text → css.</summary>
    public static ILocator Locate(this IPage page, SelectorDef def) => def switch
    {
        { Role: not null } => page.GetByRole(
            Enum.Parse<AriaRole>(def.Role, ignoreCase: true), new() { Name = def.Name, Exact = false }),
        { Text: not null } => page.GetByText(def.Text),
        { Css: not null } => page.Locator(def.Css),
        _ => throw new InvalidOperationException("SelectorDef vazio: precisa de css, role+name ou text"),
    };
}

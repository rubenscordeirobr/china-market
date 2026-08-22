using System.Globalization;
using System.Text;

namespace ChinaMarket.Core.Text;

/// <summary>
/// Normalização leve de título para <c>supplier_product.title_normalized</c>: lowercase, sem
/// acento, espaços colapsados. Compartilhado entre o pipeline de upsert (Worker.Supplier) e o
/// filtro de texto do catálogo (Web, spec 01-06). O normalizador completo (marca/modelo/atributos)
/// é da fase 03.
/// </summary>
public static class TitleNormalizerLite
{
    /// <summary>Normaliza o título ("Fone TWS Preto — 2ª Geração" → "fone tws preto — 2a geracao").</summary>
    public static string Normalize(string title)
    {
        // FormKD: decompõe acentos E compatibilidade ("ª" → "a", "²" → "2")
        var decomposed = title.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSpace = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0)
                    sb.Append(' ');
                lastWasSpace = true;
                continue;
            }

            lastWasSpace = false;
            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString().TrimEnd();
    }
}

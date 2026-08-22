using System.Text.Json;
using ChinaMarket.Scraping.Core.Fingerprints;

namespace ChinaMarket.Scraping.Core.State;

/// <summary>
/// Init script anti-detecção (§5.1 L1): patch de <c>navigator.webdriver</c>, <c>chrome</c>,
/// <c>permissions</c> e spoof de WebGL, tudo coerente com o <see cref="BrowserFingerprint"/> da sessão.
/// Injetado via <c>AddInitScriptAsync</c> (roda antes de qualquer script da página).
/// </summary>
public static class StealthScripts
{
    private const string Template = """
        (() => {
          const def = (o, p, v) => Object.defineProperty(o, p, { get: () => v, configurable: true });
          def(navigator, 'webdriver', undefined);
          def(navigator, 'hardwareConcurrency', {{HW}});
          def(navigator, 'deviceMemory', {{MEM}});
          def(navigator, 'platform', '{{PLATFORM}}');
          def(navigator, 'languages', {{LANGS}});
          window.chrome = window.chrome || { runtime: {}, loadTimes() {}, csi() {}, app: {} };
          const origQuery = window.navigator.permissions && window.navigator.permissions.query
            ? window.navigator.permissions.query.bind(window.navigator.permissions) : null;
          if (origQuery) {
            window.navigator.permissions.query = (p) => p && p.name === 'notifications'
              ? Promise.resolve({ state: Notification.permission }) : origQuery(p);
          }
          const patchGL = (proto) => {
            if (!proto) return;
            const getParameter = proto.getParameter;
            proto.getParameter = function (param) {
              if (param === 37445) return '{{VENDOR}}';
              if (param === 37446) return '{{RENDERER}}';
              return getParameter.call(this, param);
            };
          };
          patchGL(typeof WebGLRenderingContext !== 'undefined' ? WebGLRenderingContext.prototype : null);
          patchGL(typeof WebGL2RenderingContext !== 'undefined' ? WebGL2RenderingContext.prototype : null);
          def(navigator, 'plugins', [1, 2, 3, 4, 5]);
        })();
        """;

    /// <summary>Renderiza o init script substituindo os placeholders pelos valores do fingerprint.</summary>
    public static string Render(BrowserFingerprint fp) => Template
        .Replace("{{HW}}", fp.HardwareConcurrency.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{{MEM}}", fp.DeviceMemory.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{{PLATFORM}}", JsInner(fp.Platform), StringComparison.Ordinal)
        .Replace("{{LANGS}}", JsonSerializer.Serialize(fp.Languages), StringComparison.Ordinal)
        .Replace("{{VENDOR}}", JsInner(fp.WebglVendor), StringComparison.Ordinal)
        .Replace("{{RENDERER}}", JsInner(fp.WebglRenderer), StringComparison.Ordinal);

    // PLATFORM/VENDOR/RENDERER estão dentro de aspas simples no template; escapamos aspas e barras.
    private static string JsInner(string raw) => raw.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
}

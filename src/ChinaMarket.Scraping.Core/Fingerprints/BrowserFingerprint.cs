namespace ChinaMarket.Scraping.Core.Fingerprints;

/// <summary>
/// Identidade de navegador coerente (UA · viewport · timezone · locale · WebGL) usada na sessão
/// (§5.1 L1). Serializada em <c>bot_session.fingerprint</c> (jsonb) para reuso sticky.
/// </summary>
/// <param name="Id">Id do perfil no <c>profiles.pt-BR.json</c>.</param>
/// <param name="UserAgent">User-Agent completo (major do Chrome == Chromium do Playwright).</param>
/// <param name="Width">Largura do viewport.</param>
/// <param name="Height">Altura do viewport.</param>
/// <param name="DeviceScaleFactor">DPR do dispositivo (1 comum, 2 retina).</param>
/// <param name="Platform"><c>navigator.platform</c>: Win32 | MacIntel | Linux x86_64.</param>
/// <param name="HardwareConcurrency"><c>navigator.hardwareConcurrency</c>.</param>
/// <param name="DeviceMemory"><c>navigator.deviceMemory</c> (GB).</param>
/// <param name="WebglVendor">UNMASKED_VENDOR_WEBGL.</param>
/// <param name="WebglRenderer">UNMASKED_RENDERER_WEBGL.</param>
/// <param name="Languages"><c>navigator.languages</c> (pt-BR primeiro).</param>
/// <param name="Locale">Locale do context.</param>
/// <param name="TimezoneId">Timezone IANA.</param>
/// <param name="Latitude">Geolocalização (latitude).</param>
/// <param name="Longitude">Geolocalização (longitude).</param>
public sealed record BrowserFingerprint(
    string Id,
    string UserAgent,
    int Width,
    int Height,
    float DeviceScaleFactor,
    string Platform,
    int HardwareConcurrency,
    int DeviceMemory,
    string WebglVendor,
    string WebglRenderer,
    string[] Languages,
    string Locale = "pt-BR",
    string TimezoneId = "America/Sao_Paulo",
    double Latitude = -27.10,
    double Longitude = -52.61);

using System.Security.Cryptography;
using System.Text.Json;
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Scraping.Core.Fingerprints;

/// <summary>Carrega os perfis de <c>profiles.pt-BR.json</c> (copiado para o output) uma única vez.</summary>
public sealed class JsonFingerprintStore : IFingerprintStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BrowserFingerprint[] _profiles;
    private readonly Dictionary<string, BrowserFingerprint> _byId;

    /// <summary>Lê e valida o arquivo de perfis do caminho informado.</summary>
    public JsonFingerprintStore(string path)
    {
        var json = File.ReadAllText(path);
        _profiles = JsonSerializer.Deserialize<BrowserFingerprint[]>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Arquivo de fingerprints vazio: {path}");
        if (_profiles.Length == 0)
            throw new InvalidOperationException($"Nenhum perfil em {path}");
        _byId = _profiles.ToDictionary(p => p.Id, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserFingerprint> All => _profiles;

    /// <inheritdoc />
    public BrowserFingerprint Pick(PlatformCode platform, int? accountId)
    {
        // Determinístico por conta (mesmo "computador" sempre); anônimo → aleatório seguro.
        var index = accountId is { } id
            ? (int)((uint)id % (uint)_profiles.Length)
            : RandomNumberGenerator.GetInt32(_profiles.Length);
        return _profiles[index];
    }

    /// <inheritdoc />
    public BrowserFingerprint GetById(string id) =>
        _byId.TryGetValue(id, out var fp) ? fp : throw new KeyNotFoundException($"Fingerprint '{id}' não existe.");
}

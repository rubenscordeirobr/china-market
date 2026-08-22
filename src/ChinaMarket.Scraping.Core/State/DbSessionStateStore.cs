using System.Security.Cryptography;
using ChinaMarket.Core.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Scraping.Core.State;

/// <summary>
/// Grava/lê o <c>storage_state_encrypted</c> cifrado com <see cref="IDataProtector"/> (propósito
/// versionado). Chave rotacionada/perdida → <see cref="CryptographicException"/> vira <c>null</c>,
/// forçando uma sessão nova em vez de quebrar o worker.
/// </summary>
public sealed class DbSessionStateStore(IDbContextFactory<AppDbContext> factory, IDataProtectionProvider dp) : ISessionStateStore
{
    /// <summary>Propósito do protector — versionado para permitir rotação futura do esquema.</summary>
    public const string Purpose = "ChinaMarket.BotSession.StorageState.v1";

    private readonly IDataProtector _protector = dp.CreateProtector(Purpose);

    /// <inheritdoc />
    public async Task<string?> LoadAsync(Guid sessionId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var enc = await db.BotSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.StorageStateEncrypted)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(enc))
            return null;
        try
        {
            return _protector.Unprotect(enc);
        }
        catch (CryptographicException)
        {
            return null; // chave perdida/rotacionada → força novo login/sessão
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(Guid sessionId, string storageStateJson, CancellationToken ct)
    {
        // Nunca grava em claro: só o texto cifrado (prefixo Data Protection) vai para a coluna.
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.BotSessions.Where(s => s.Id == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.StorageStateEncrypted, _protector.Protect(storageStateJson)), ct);
    }
}

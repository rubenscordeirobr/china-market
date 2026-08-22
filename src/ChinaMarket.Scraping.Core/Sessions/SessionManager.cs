using System.Text.Json;
using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Proxies;
using ChinaMarket.Scraping.Core.State;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Proxy = ChinaMarket.Core.Entities.Proxy;

namespace ChinaMarket.Scraping.Core.Sessions;

/// <summary>
/// Escolhe conta + proxy saudável + fingerprint coerente + storageState, cria o context com stealth e,
/// no release, persiste cookies, ajusta score do proxy e aplica rotação/cooldown (§4.1, §5.1, §5.3).
/// Uma identidade = (conta, fingerprint, proxy sticky, storageState); nunca mistura cookies de uma
/// identidade com o IP de outra.
/// </summary>
public sealed class SessionManager(
    IDbContextFactory<AppDbContext> factory,
    IProxyPool proxies,
    IFingerprintStore fingerprints,
    ISessionStateStore states,
    PlaywrightSessionFactory contexts,
    IDataProtectionProvider dp,
    IOptions<SessionOptions> opt,
    ChinaMarketMetrics metrics,
    ILogger<SessionManager> log) : ISessionManager
{
    /// <inheritdoc />
    public async Task<BotSessionLease> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct)
    {
        var policy = opt.Value.Platforms[platform.ToString()];
        var now = DateTimeOffset.UtcNow;
        await using var db = await factory.CreateDbContextAsync(ct);

        // 1) Conta (obrigatória em compra ou por política): Active, menos usada primeiro.
        PlatformAccount? account = null;
        var requiresAccount = policy.RequiresAccount || purpose == SessionPurpose.Purchase;
        if (requiresAccount)
        {
            var platformId = (short)(int)platform;
            account = await db.PlatformAccounts
                .Where(a => a.PlatformId == platformId && a.Status == AccountStatus.Active)
                .OrderBy(a => a.LastLoginOk)
                .FirstOrDefaultAsync(ct)
                ?? throw new NoAccountAvailableException(platform);
        }

        // 2) Sessão reutilizável (sticky): Active, não expirada, abaixo do limite, mesma conta/plataforma.
        var accountId = account?.Id;
        var session = await db.BotSessions
            .Where(s => s.Status == SessionStatus.Active && s.ExpiresAt > now
                        && s.RequestsCount < opt.Value.MaxRequestsPerSession
                        && s.Platform == platform
                        && s.PlatformAccountId == accountId)
            .OrderByDescending(s => s.ExpiresAt)
            .FirstOrDefaultAsync(ct);

        Proxy? proxy = null;
        if (session is not null && session.ProxyId is not null)
            proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == session.ProxyId && (p.BannedUntil == null || p.BannedUntil < now), ct);

        BrowserFingerprint fp;
        if (session is null || (policy.RequiresProxy && proxy is null))
        {
            // 3) Nova identidade: proxy + fingerprint novos; nunca reaproveitar cookies com outro IP (§5.3).
            proxy = policy.RequiresProxy
                ? await proxies.LeaseAsync(policy.ProxyCountry, ct) ?? throw new NoProxyAvailableException(platform)
                : null;
            fp = fingerprints.Pick(platform, accountId);
            session = new BotSession
            {
                Id = Guid.NewGuid(),
                Platform = platform,
                PlatformAccountId = accountId,
                ProxyId = proxy?.Id,
                Fingerprint = JsonSerializer.SerializeToDocument(fp),
                Status = SessionStatus.Active,
                RequestsCount = 0,
                ExpiresAt = now.Add(opt.Value.SessionTtl).ToUniversalTime(),
            };
            db.BotSessions.Add(session);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            fp = session.Fingerprint.Deserialize<BrowserFingerprint>()
                 ?? fingerprints.Pick(platform, accountId);
        }

        var proxyPass = proxy?.PasswordEncrypted is null
            ? null
            : dp.CreateProtector(ProxyImporter.Purpose).Unprotect(proxy.PasswordEncrypted);

        var ctx = await contexts.CreateContextAsync(session.Id, fp, proxy, proxyPass, ct);
        metrics.SessionsAcquired.Add(1,
            new("platform", platform.ToString()),
            new("reused", (session.RequestsCount > 0).ToString()));

        var lease = new BotSessionLease
        {
            SessionId = session.Id,
            Platform = platform,
            PlatformAccountId = accountId,
            ProxyId = proxy?.Id,
            Fingerprint = fp,
            Context = ctx,
            RequestsAtAcquire = session.RequestsCount,
        };
        lease.OnDispose = async () =>
        {
            if (ctx.Browser?.IsConnected == true)
                await ctx.CloseAsync();
        };
        return lease;
    }

    /// <inheritdoc />
    public async Task ReleaseAsync(BotSessionLease lease, SessionOutcome outcome, CancellationToken ct)
    {
        try
        {
            // Persiste cookies novos só quando a sessão continua confiável.
            if (outcome is SessionOutcome.Ok or SessionOutcome.Suspicious)
            {
                try
                {
                    var storageJson = await lease.Context.StorageStateAsync();
                    await states.SaveAsync(lease.SessionId, storageJson, ct);
                }
                catch (PlaywrightException ex)
                {
                    log.LogWarning(ex, "Falha ao capturar storageState da sessão {SessionId}", lease.SessionId);
                }
            }

            var requests = lease.RequestsAtAcquire + lease.RequestsDelta;
            var newStatus = outcome switch
            {
                SessionOutcome.Blocked or SessionOutcome.SessionExpired => SessionStatus.Expired,
                _ when requests >= opt.Value.MaxRequestsPerSession => SessionStatus.Expired, // rotação
                _ => SessionStatus.Active,
            };

            await using var db = await factory.CreateDbContextAsync(ct);
            await db.BotSessions.Where(s => s.Id == lease.SessionId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.RequestsCount, requests)
                    .SetProperty(x => x.Status, newStatus), ct);

            if (lease.ProxyId is { } pid)
                await proxies.ReportAsync(pid, outcome, ct);

            if (lease.PlatformAccountId is { } aid)
            {
                if (outcome is SessionOutcome.Blocked)
                    await db.PlatformAccounts.Where(a => a.Id == aid)
                        .ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, AccountStatus.Locked), ct);
                else if (outcome is SessionOutcome.SessionExpired)
                    await db.PlatformAccounts.Where(a => a.Id == aid)
                        .ExecuteUpdateAsync(a => a.SetProperty(x => x.Status, AccountStatus.NeedsLogin), ct);
            }

            metrics.SessionReleases.Add(1,
                new("platform", lease.Platform.ToString()),
                new("outcome", outcome.ToString()));
        }
        finally
        {
            if (lease.Context.Browser?.IsConnected == true)
                await lease.Context.CloseAsync();
        }
    }
}

using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Observability;
using ChinaMarket.Scraping.Core.Browser;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Proxies;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Scraping.Core.State;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using NSubstitute;
using Xunit;
using Proxy = ChinaMarket.Core.Entities.Proxy;

namespace ChinaMarket.ScraperTests.Sessions;

[Collection(SessionsCollection.Name)]
[Trait("Category", "Sessions")]
public sealed class SessionManagerTests(SessionsFixture fx)
{
    private readonly IDataProtectionProvider _dp = DataProtectionProvider.Create("ChinaMarketSessionMgr");

    private sealed class FakeBrowserProvider : IBrowserProvider
    {
        public BrowserNewContextOptions? LastOptions { get; private set; }
        public IBrowserContext Context { get; } = Substitute.For<IBrowserContext>();

        public FakeBrowserProvider(string storageStateJson)
        {
            Context.StorageStateAsync(Arg.Any<BrowserContextStorageStateOptions>()).Returns(storageStateJson);
        }

        public int OpenContexts => 0;
        public Task<IBrowser> GetBrowserAsync(BrowserLaunchProfile profile, CancellationToken ct) => throw new NotSupportedException();
        public Task<IBrowserContext> NewContextAsync(BrowserLaunchProfile profile, BrowserNewContextOptions options, CancellationToken ct)
        {
            LastOptions = options;
            return Task.FromResult(Context);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private (SessionManager Manager, FakeBrowserProvider Browsers) Build(SessionOptions? options = null, string storageState = """{"cookies":[],"origins":[]}""")
    {
        var proxyOpt = Microsoft.Extensions.Options.Options.Create(new ProxyOptions { MinHealthToLease = 40, QuarantineAfterBlock = TimeSpan.FromHours(1) });
        var pool = new DbProxyPool(fx.DbFactory, fx.Redis, proxyOpt, new ChinaMarketMetrics());
        var fps = new JsonFingerprintStore(Path.Combine(AppContext.BaseDirectory, "Fingerprints", "profiles.pt-BR.json"));
        var states = new DbSessionStateStore(fx.DbFactory, _dp);
        var browsers = new FakeBrowserProvider(storageState);
        var factory = new PlaywrightSessionFactory(browsers, states, Microsoft.Extensions.Options.Options.Create(new BrowserOptions()));
        var manager = new SessionManager(fx.DbFactory, pool, fps, states, factory, _dp,
            Microsoft.Extensions.Options.Options.Create(options ?? new SessionOptions()),
            new ChinaMarketMetrics(), NullLogger<SessionManager>.Instance);
        return (manager, browsers);
    }

    private async Task ResetAsync()
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        await db.BotSessions.ExecuteDeleteAsync();
        await db.Proxies.ExecuteDeleteAsync();
        await db.PlatformAccounts.ExecuteDeleteAsync();
        var server = fx.Redis.GetServer(fx.Redis.GetEndPoints()[0]);
        foreach (var key in server.Keys(pattern: "proxy:lease:*"))
            await fx.Redis.GetDatabase().KeyDeleteAsync(key);
    }

    private async Task<int> SeedBrProxyAsync(int health = 90)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var p = new Proxy { Host = $"192.168.0.{health}", Port = 9000, Type = ProxyType.Residential, Country = "BR", HealthScore = health };
        db.Proxies.Add(p);
        await db.SaveChangesAsync();
        return p.Id;
    }

    private async Task<int> SeedAccountAsync(PlatformCode platform)
    {
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var a = new PlatformAccount
        {
            PlatformId = (short)(int)platform,
            LoginEncrypted = "enc",
            SecretRef = "vault://x",
            Status = AccountStatus.Active,
        };
        db.PlatformAccounts.Add(a);
        await db.SaveChangesAsync();
        return a.Id;
    }

    [Fact] // Cenário 1
    public async Task Rakumart_Scrape_cria_sessao_anonima_sem_proxy_com_locale_ptBR()
    {
        await ResetAsync();
        var (manager, browsers) = Build();

        var lease = await manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Scrape, CancellationToken.None);

        lease.ProxyId.Should().BeNull();
        lease.PlatformAccountId.Should().BeNull();
        browsers.LastOptions!.Locale.Should().Be("pt-BR");
        browsers.LastOptions.TimezoneId.Should().Be("America/Sao_Paulo");

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var session = await db.BotSessions.AsNoTracking().FirstAsync(s => s.Id == lease.SessionId);
        session.Platform.Should().Be(PlatformCode.Rakumart);
        session.Status.Should().Be(SessionStatus.Active);
        session.Fingerprint.RootElement.GetProperty("UserAgent").GetString().Should().Contain("Chrome/131");
    }

    [Fact] // Cenário 4
    public async Task Release_Ok_e_novo_Acquire_reutiliza_sessao_e_carrega_cookies()
    {
        await ResetAsync();
        var cookieJson = """{"cookies":[{"name":"s","value":"v"}],"origins":[]}""";
        var (manager, browsers) = Build(storageState: cookieJson);

        var first = await manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Scrape, CancellationToken.None);
        await manager.ReleaseAsync(first, SessionOutcome.Ok, CancellationToken.None);

        var second = await manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Scrape, CancellationToken.None);

        second.SessionId.Should().Be(first.SessionId);                  // mesma bot_session (sticky)
        second.Fingerprint.Id.Should().Be(first.Fingerprint.Id);        // mesmo "computador"
        browsers.LastOptions!.StorageState.Should().Be(cookieJson);     // cookies do run anterior carregados
    }

    [Fact] // Cenário 6
    public async Task Release_Blocked_penaliza_proxy_expira_sessao_e_trava_conta()
    {
        await ResetAsync();
        await SeedBrProxyAsync(90);
        var accountId = await SeedAccountAsync(PlatformCode.Shopee);
        var (manager, _) = Build();

        var lease = await manager.AcquireAsync(PlatformCode.Shopee, SessionPurpose.Scrape, CancellationToken.None);
        lease.ProxyId.Should().NotBeNull();
        lease.PlatformAccountId.Should().Be(accountId);

        await manager.ReleaseAsync(lease, SessionOutcome.Blocked, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        (await db.Proxies.Where(p => p.Id == lease.ProxyId).Select(p => p.HealthScore).FirstAsync()).Should().Be(50);
        (await db.Proxies.Where(p => p.Id == lease.ProxyId).Select(p => p.BannedUntil).FirstAsync()).Should().NotBeNull();
        (await db.BotSessions.Where(s => s.Id == lease.SessionId).Select(s => s.Status).FirstAsync()).Should().Be(SessionStatus.Expired);
        (await db.PlatformAccounts.Where(a => a.Id == accountId).Select(a => a.Status).FirstAsync()).Should().Be(AccountStatus.Locked);
    }

    [Fact] // Cenário 7
    public async Task Rotacao_por_limite_expira_sessao_e_forca_nova_identidade()
    {
        await ResetAsync();
        var (manager, _) = Build(new SessionOptions { MaxRequestsPerSession = 1 });

        var first = await manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Scrape, CancellationToken.None);
        first.IncrementRequests(); // atinge o limite
        await manager.ReleaseAsync(first, SessionOutcome.Ok, CancellationToken.None);

        await using (var db = await fx.DbFactory.CreateDbContextAsync())
            (await db.BotSessions.Where(s => s.Id == first.SessionId).Select(s => s.Status).FirstAsync()).Should().Be(SessionStatus.Expired);

        var second = await manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Scrape, CancellationToken.None);
        second.SessionId.Should().NotBe(first.SessionId); // identidade nova
    }

    [Fact] // Cenário 9
    public async Task Sem_proxy_saudavel_lanca_NoProxyAvailable_sem_abrir_browser()
    {
        await ResetAsync();
        var (manager, browsers) = Build();

        var act = () => manager.AcquireAsync(PlatformCode.AliExpress, SessionPurpose.Scrape, CancellationToken.None);

        (await act.Should().ThrowAsync<NoProxyAvailableException>())
            .Which.Platform.Should().Be(PlatformCode.AliExpress);
        browsers.LastOptions.Should().BeNull("nenhum context deve ser criado sem proxy");
    }

    [Fact] // Purchase sempre exige conta, mesmo com RequiresAccount=false na política
    public async Task Purchase_sem_conta_ativa_lanca_NoAccountAvailable()
    {
        await ResetAsync();
        var (manager, _) = Build();

        var act = () => manager.AcquireAsync(PlatformCode.Rakumart, SessionPurpose.Purchase, CancellationToken.None);

        await act.Should().ThrowAsync<NoAccountAvailableException>();
    }

    [Fact]
    public async Task Nunca_mistura_cookies_com_proxy_novo()
    {
        await ResetAsync();
        var goodProxy = await SeedBrProxyAsync(90);

        // Sessão antiga apontando para um proxy BANIDO, com cookies gravados.
        var oldSessionId = Guid.NewGuid();
        int bannedProxyId;
        await using (var db = await fx.DbFactory.CreateDbContextAsync())
        {
            var banned = new Proxy { Host = "192.168.9.9", Port = 9000, Type = ProxyType.Residential, Country = "BR", HealthScore = 80, BannedUntil = DateTimeOffset.UtcNow.AddHours(1) };
            db.Proxies.Add(banned);
            await db.SaveChangesAsync();
            bannedProxyId = banned.Id;

            db.BotSessions.Add(new BotSession
            {
                Id = oldSessionId,
                Platform = PlatformCode.AliExpress,
                ProxyId = bannedProxyId,
                StorageStateEncrypted = _dp.CreateProtector(DbSessionStateStore.Purpose).Protect("""{"cookies":[{"name":"old","value":"x"}]}"""),
                Status = SessionStatus.Active,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(6),
            });
            await db.SaveChangesAsync();
        }

        var (manager, browsers) = Build();
        var lease = await manager.AcquireAsync(PlatformCode.AliExpress, SessionPurpose.Scrape, CancellationToken.None);

        lease.SessionId.Should().NotBe(oldSessionId);       // não reaproveita a sessão do proxy banido
        lease.ProxyId.Should().Be(goodProxy);               // pega o proxy saudável
        browsers.LastOptions!.StorageState.Should().BeNull(); // sem cookies da identidade antiga
    }
}

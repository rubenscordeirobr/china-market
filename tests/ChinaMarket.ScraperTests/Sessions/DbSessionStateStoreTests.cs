using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.State;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.ScraperTests.Sessions;

[Collection(SessionsCollection.Name)]
[Trait("Category", "Sessions")]
public sealed class DbSessionStateStoreTests(SessionsFixture fx)
{
    private const string StorageJson = """{"cookies":[{"name":"session","value":"abc123"}],"origins":[]}""";

    private async Task<Guid> NewSessionAsync()
    {
        var id = Guid.NewGuid();
        await using var db = await fx.DbFactory.CreateDbContextAsync();
        db.BotSessions.Add(new BotSession
        {
            Id = id,
            Platform = PlatformCode.AliExpress,
            Status = SessionStatus.Active,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(12),
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Round_trip_cifra_e_decifra_e_grava_texto_opaco()
    {
        var id = await NewSessionAsync();
        var dp = DataProtectionProvider.Create("ChinaMarketTests");
        var store = new DbSessionStateStore(fx.DbFactory, dp);

        await store.SaveAsync(id, StorageJson, CancellationToken.None);

        await using var db = await fx.DbFactory.CreateDbContextAsync();
        var raw = await db.BotSessions.AsNoTracking().Where(s => s.Id == id).Select(s => s.StorageStateEncrypted).FirstAsync();
        raw.Should().NotBeNull();
        raw.Should().NotContain("cookies");      // não é JSON legível
        raw.Should().StartWith("CfDJ8");          // prefixo Data Protection

        (await store.LoadAsync(id, CancellationToken.None)).Should().Be(StorageJson);
    }

    [Fact]
    public async Task Chave_diferente_faz_Load_retornar_null_sem_lancar()
    {
        var id = await NewSessionAsync();
        var writer = new DbSessionStateStore(fx.DbFactory, DataProtectionProvider.Create("RingA"));
        await writer.SaveAsync(id, StorageJson, CancellationToken.None);

        var reader = new DbSessionStateStore(fx.DbFactory, DataProtectionProvider.Create("RingB"));
        var result = await reader.LoadAsync(id, CancellationToken.None);

        result.Should().BeNull(); // CryptographicException engolida → força nova sessão
    }

    [Fact]
    public async Task Load_de_sessao_sem_state_retorna_null()
    {
        var id = await NewSessionAsync();
        var store = new DbSessionStateStore(fx.DbFactory, DataProtectionProvider.Create("ChinaMarketTests"));

        (await store.LoadAsync(id, CancellationToken.None)).Should().BeNull();
    }
}

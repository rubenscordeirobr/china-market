using ChinaMarket.Core.Data;
using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Security;
using ChinaMarket.UnitTests.Fixtures;
using ChinaMarket.Web.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.UnitTests.Web;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Web")]
public sealed class AdminSeederTests(PostgresFixture pg)
{
    private static ServiceCollection BuildServices(string connectionString, AdminOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddChinaMarketData(connectionString);
        services.AddSingleton(Options.Create(options));
        services.AddIdentityCore<AppUser>().AddRoles<AppRole>().AddEntityFrameworkStores<AppDbContext>();
        // Identity precisa de DbContext scoped além da factory (spec 00-05):
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());
        return services;
    }

    private static AdminSeeder CreateSeeder(ServiceProvider sp) => new(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<IOptions<AdminOptions>>(),
        NullLogger<AdminSeeder>.Instance);

    [Fact]
    public async Task Seeder_e_idempotente()
    {
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "admin_seeder_test");
        var services = BuildServices(cs, new AdminOptions { Email = "admin@test.local", Password = "Str0ng-Pass-123!" });
        await using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        var seeder = CreateSeeder(sp);
        await seeder.StartAsync(default);
        await seeder.StartAsync(default);   // 2ª subida: não duplica nem altera a senha

        await using var check = await factory.CreateDbContextAsync();
        (await check.Users.CountAsync()).Should().Be(1);
        (await check.Roles.CountAsync()).Should().Be(2);

        var admin = await check.Users.SingleAsync();
        admin.Email.Should().Be("admin@test.local");
        admin.PasswordHash.Should().NotBeNullOrEmpty();
        var adminRoleId = await check.Roles.Where(r => r.Name == Roles.Admin).Select(r => r.Id).SingleAsync();
        (await check.UserRoles.CountAsync(ur => ur.UserId == admin.Id && ur.RoleId == adminRoleId)).Should().Be(1);
    }

    [Fact]
    public async Task Seeder_sem_credenciais_cria_roles_e_nao_lanca()
    {
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "admin_seeder_noopts_test");
        var services = BuildServices(cs, new AdminOptions { Email = "", Password = "" });
        await using var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.MigrateAsync();

        var seeder = CreateSeeder(sp);
        await seeder.Invoking(s => s.StartAsync(default)).Should().NotThrowAsync();

        await using var check = await factory.CreateDbContextAsync();
        (await check.Users.CountAsync()).Should().Be(0);
        (await check.Roles.CountAsync()).Should().Be(2);
    }
}

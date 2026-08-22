using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ChinaMarket.Core.Data;

/// <summary>Aplicação de migrations no startup. Chamado apenas pelo Web — Workers nunca migram.</summary>
public static class MigrationExtensions
{
    /// <summary>Aplica as migrations pendentes do <see cref="AppDbContext"/> (idempotente).</summary>
    public static async Task MigrateDatabaseAsync(this IHost host, CancellationToken ct = default)
    {
        using var scope = host.Services.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.MigrateAsync(ct);
    }
}

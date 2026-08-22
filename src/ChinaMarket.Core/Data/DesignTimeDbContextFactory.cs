using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Pgvector.EntityFrameworkCore;

namespace ChinaMarket.Core.Data;

/// <summary>
/// Fábrica usada pelo <c>dotnet ef</c> em design-time (o Program.cs do Web não registra o contexto).
/// A connection string vem de <c>ConnectionStrings__Postgres</c> ou de um padrão local de dev.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
                 ?? "Host=localhost;Database=chinamarket;Username=chinamarket;Password=chinamarket";
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, npg => npg.UseVector()).UseSnakeCaseNamingConvention().Options;
        return new AppDbContext(opts);
    }
}

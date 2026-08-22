using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pgvector.EntityFrameworkCore;

namespace ChinaMarket.Core.Data;

/// <summary>Registro do acesso a dados do ChinaMarket (Web e Workers usam o mesmo método).</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registra a <c>IDbContextFactory&lt;AppDbContext&gt;</c> com Npgsql + pgvector,
    /// retry transitório e nomes snake_case (arquitetura §1.3).
    /// </summary>
    public static IServiceCollection AddChinaMarketData(this IServiceCollection services, string connectionString) =>
        services.AddDbContextFactory<AppDbContext>(o => o
            .UseNpgsql(connectionString, npg => npg.UseVector().EnableRetryOnFailure(3))
            .UseSnakeCaseNamingConvention());
}

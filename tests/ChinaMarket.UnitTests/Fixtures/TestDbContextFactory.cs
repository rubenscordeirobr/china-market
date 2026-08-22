using ChinaMarket.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.UnitTests.Fixtures;

/// <summary>
/// Fábrica mínima de <see cref="AppDbContext"/> para testes de componentes que dependem de
/// <see cref="IDbContextFactory{TContext}"/> (jobs do Hangfire e <c>FxRateProvider</c>).
/// </summary>
public sealed class TestDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext() => new(options);

    // Reimplementado (é default interface method) para ficar acessível direto pela classe nos testes.
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CreateDbContext());
}

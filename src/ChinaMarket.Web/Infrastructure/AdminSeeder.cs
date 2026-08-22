using ChinaMarket.Core.Entities;
using ChinaMarket.Core.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>
/// Cria as roles (<see cref="Roles.All"/>) e o usuário admin na subida do app. Idempotente:
/// subir de novo não duplica nem altera a senha. Roda depois da migration (hosted services
/// iniciam em <c>RunAsync</c>, após o <c>MigrateDatabaseAsync</c> do <c>Program</c>).
/// </summary>
public sealed class AdminSeeder(IServiceScopeFactory scopes, IOptions<AdminOptions> options, ILogger<AdminSeeder> log)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<AppRole>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        foreach (var role in Roles.All)
            if (!await roles.RoleExistsAsync(role))
                (await roles.CreateAsync(new AppRole { Name = role })).ThrowIfFailed();

        var opt = options.Value;
        var email = opt.Email;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(opt.Password))
        {
            log.LogWarning("Admin:Email/Admin:Password não configurados — seed do admin ignorado");
            return;
        }

        var admin = await users.FindByEmailAsync(email);
        if (admin is null)
        {
            admin = new AppUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = opt.DisplayName };
            (await users.CreateAsync(admin, opt.Password)).ThrowIfFailed();
            if (log.IsEnabled(LogLevel.Information))
                log.LogInformation("Usuário admin {Email} criado", email);
        }
        if (!await users.IsInRoleAsync(admin, Roles.Admin))
            (await users.AddToRoleAsync(admin, Roles.Admin)).ThrowIfFailed();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class IdentityResultExtensions
{
    public static void ThrowIfFailed(this IdentityResult r)
    {
        if (!r.Succeeded)
            throw new InvalidOperationException(string.Join("; ", r.Errors.Select(e => $"{e.Code}: {e.Description}")));
    }
}

namespace ChinaMarket.Web.Infrastructure;

/// <summary>
/// Credenciais do usuário administrador semeado na subida (seção <c>Admin</c>).
/// Nunca em <c>appsettings*.json</c>: vem de user-secrets em dev e de <c>Admin__Email</c>/<c>Admin__Password</c> em produção.
/// </summary>
public sealed class AdminOptions
{
    public const string Section = "Admin";
    public required string Email { get; init; }
    public required string Password { get; init; }
    public string DisplayName { get; init; } = "Administrador";
}

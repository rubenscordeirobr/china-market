namespace ChinaMarket.Core.Security;

/// <summary>Roles internas da aplicação (arquitetura §6; seed em 00-05).</summary>
public static class Roles
{
    public const string Admin = "Admin";
    public const string Operador = "Operador";
    public static readonly string[] All = [Admin, Operador];
}

/// <summary>Políticas nomeadas de autorização registradas no Web (spec 00-05).</summary>
public static class Policies
{
    public const string AdminOnly = "AdminOnly";
    public const string CanPurchase = "CanPurchase";     // Admin ou Operador
    public const string CanReviewMatch = "CanReviewMatch";
}

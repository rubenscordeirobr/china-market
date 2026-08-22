using Microsoft.AspNetCore.Identity;

namespace ChinaMarket.Core.Entities;

/// <summary>Papel (role) do Identity com PK <see cref="Guid"/>. Tabela <c>app_role</c>.</summary>
public sealed class AppRole : IdentityRole<Guid>;

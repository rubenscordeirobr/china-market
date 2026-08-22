using Microsoft.AspNetCore.Identity;

namespace ChinaMarket.Core.Entities;

/// <summary>Usuário da aplicação (Identity com PK <see cref="Guid"/>; login/seed em 00-05). Tabela <c>app_user</c>.</summary>
public sealed class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public ICollection<PurchaseOrder> Orders { get; set; } = [];
}

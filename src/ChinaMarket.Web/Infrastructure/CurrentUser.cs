using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>
/// Usuário autenticado corrente, para os serviços de aplicação (ex.: <c>OrderService.CreateAsync</c>
/// da fase 05 recebe o <see cref="Guid"/> via <see cref="GetIdAsync"/>). Funciona tanto em requisição
/// HTTP quanto em circuito interativo, pois lê do <see cref="AuthenticationStateProvider"/>.
/// </summary>
public interface ICurrentUser
{
    public Task<Guid> GetIdAsync();
    public Task<bool> IsInRoleAsync(string role);
}

public sealed class CurrentUser(AuthenticationStateProvider auth) : ICurrentUser
{
    public async Task<Guid> GetIdAsync()
    {
        var user = (await auth.GetAuthenticationStateAsync()).User;
        var id = user.FindFirstValue(ClaimTypes.NameIdentifier)
                 ?? throw new UnauthorizedAccessException("Usuário não autenticado");
        return Guid.Parse(id, CultureInfo.InvariantCulture);
    }

    public async Task<bool> IsInRoleAsync(string role) =>
        (await auth.GetAuthenticationStateAsync()).User.IsInRole(role);
}

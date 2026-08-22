using ChinaMarket.Core.Security;
using Hangfire.Dashboard;

namespace ChinaMarket.Web.Infrastructure;

/// <summary>Protege o dashboard do Hangfire: apenas usuários autenticados com a role <see cref="Roles.Admin"/>.</summary>
public sealed class HangfireAuthorizationFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        var user = context.GetHttpContext().User;
        return user.Identity?.IsAuthenticated == true && user.IsInRole(Roles.Admin);
    }
}

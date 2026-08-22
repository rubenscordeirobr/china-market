using System.Security.Claims;
using ChinaMarket.Core.Security;
using ChinaMarket.Web.Infrastructure;
using FluentAssertions;
using Hangfire;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace ChinaMarket.UnitTests.Web;

[Trait("Category", "Web")]
public sealed class HangfireAuthorizationFilterTests
{
    private static AspNetCoreDashboardContext CreateContext(ClaimsPrincipal user) =>
        new(Substitute.For<JobStorage>(), new DashboardOptions(), new DefaultHttpContext
        {
            User = user,
            // O ctor do AspNetCoreDashboardContext resolve serviços opcionais do RequestServices.
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        });

    private static ClaimsPrincipal UserWithRole(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], authenticationType: "Test"));

    [Fact]
    public void Autoriza_usuario_autenticado_com_role_Admin()
    {
        var filter = new HangfireAuthorizationFilter();

        filter.Authorize(CreateContext(UserWithRole(Roles.Admin))).Should().BeTrue();
    }

    [Fact]
    public void Nega_usuario_autenticado_sem_role_Admin()
    {
        var filter = new HangfireAuthorizationFilter();

        filter.Authorize(CreateContext(UserWithRole(Roles.Operador))).Should().BeFalse();
    }

    [Fact]
    public void Nega_usuario_anonimo()
    {
        var filter = new HangfireAuthorizationFilter();

        filter.Authorize(CreateContext(new ClaimsPrincipal(new ClaimsIdentity()))).Should().BeFalse();
    }
}

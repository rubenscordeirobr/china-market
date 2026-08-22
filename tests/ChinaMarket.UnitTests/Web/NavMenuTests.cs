using Bunit;
using Bunit.TestDoubles;
using ChinaMarket.Core.Security;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using Xunit;

namespace ChinaMarket.UnitTests.Web;

[Trait("Category", "Web")]
public sealed class NavMenuTests : TestContext   // bunit 1.x: TestContext (BunitContext é a API do bUnit v2)
{
    private IRenderedComponent<ChinaMarket.Web.Components.Layout.NavMenu> RenderNavMenu(string userName, params string[] roles)
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = this.AddTestAuthorization();
        auth.SetAuthorized(userName);
        auth.SetRoles(roles);
        return RenderComponent<ChinaMarket.Web.Components.Layout.NavMenu>();
    }

    [Fact]
    public void NavMenu_com_admin_contem_as_rotas_das_5_telas()
    {
        var cut = RenderNavMenu("admin@test.local", Roles.Admin);
        var hrefs = cut.FindAll("a").Select(a => a.GetAttribute("href")).ToList();
        hrefs.Should().Contain(["oportunidades", "revisao", "pedidos", "operacoes", "hangfire"]);
    }

    [Fact]
    public void NavMenu_sem_role_admin_oculta_o_grupo_operacoes()
    {
        var cut = RenderNavMenu("operador@test.local", Roles.Operador);
        var hrefs = cut.FindAll("a").Select(a => a.GetAttribute("href")).ToList();
        hrefs.Should().Contain(["oportunidades", "revisao", "pedidos"]);
        hrefs.Should().NotContain(["operacoes", "hangfire"]);
    }
}

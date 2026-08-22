using System.Net;
using System.Text.RegularExpressions;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ChinaMarket.UnitTests.Web;

/// <summary>
/// Fluxo real de login/logout (spec 00-05) contra o host completo: SSR estático do
/// <c>Login.razor</c>, antiforgery, cookie <c>chinamarket.auth</c> e Hangfire restrito a Admin.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Web")]
public sealed class LoginFlowTests(PostgresFixture pg)
{
    private const string AdminEmail = "admin@test.local";
    private const string AdminPassword = "Str0ng-Pass-123!";

    private async Task<WebApplicationFactory<Program>> CreateFactoryAsync()
    {
        var cs = await TestDatabases.EnsureAsync(pg.ConnectionString, "login_flow_test");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Postgres", cs);
            b.UseSetting("ConnectionStrings:Hangfire", cs);
            b.UseSetting("Admin:Email", AdminEmail);
            b.UseSetting("Admin:Password", AdminPassword);
        });
    }

    /// <summary>Extrai os campos hidden do form SSR (antiforgery <c>__RequestVerificationToken</c> e <c>_handler</c>).</summary>
    private static Dictionary<string, string> ExtractHiddenFields(string html)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in Regex.Matches(html, "<input[^>]*>", RegexOptions.IgnoreCase))
        {
            var tag = input.Value;
            if (!Regex.IsMatch(tag, "type=[\"']hidden[\"']", RegexOptions.IgnoreCase))
                continue;
            var name = Regex.Match(tag, "name=[\"']([^\"']+)[\"']", RegexOptions.IgnoreCase);
            var value = Regex.Match(tag, "value=[\"']([^\"']*)[\"']", RegexOptions.IgnoreCase);
            if (name.Success)
                fields[name.Groups[1].Value] = value.Success ? value.Groups[1].Value : "";
        }

        return fields;
    }

    private static async Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string email, string password, string returnUrl = "")
    {
        var loginUrl = string.IsNullOrEmpty(returnUrl) ? "/Account/Login" : $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
        using var loginPage = await client.GetAsync(loginUrl);
        loginPage.StatusCode.Should().Be(HttpStatusCode.OK);

        var fields = ExtractHiddenFields(await loginPage.Content.ReadAsStringAsync());
        fields.Should().ContainKey("__RequestVerificationToken", "o form SSR precisa do token antiforgery");
        fields["Input.Email"] = email;
        fields["Input.Password"] = password;

        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync(loginUrl, content);
    }

    [Fact]
    public async Task Get_pagina_protegida_anonimo_redireciona_para_login_com_returnUrl()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/oportunidades");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        var location = response.Headers.Location!.ToString();
        location.Should().Contain("/Account/Login").And.Contain("oportunidades");
    }

    [Fact]
    public async Task Post_login_valido_emite_cookie_chinamarket_auth_e_redireciona_para_returnUrl()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await PostLoginAsync(client, AdminEmail, AdminPassword, "oportunidades");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.TryGetValues("Set-Cookie", out var setCookies).Should().BeTrue();
        setCookies!.Should().Contain(c => c.StartsWith("chinamarket.auth=", StringComparison.Ordinal));
        response.Headers.Location!.ToString().Should().Contain("oportunidades");
    }

    [Fact]
    public async Task Post_login_com_senha_errada_reexibe_o_form_com_erro_e_sem_cookie()
    {
        await using var factory = await CreateFactoryAsync();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await PostLoginAsync(client, AdminEmail, "Senha-Errada-999!");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // O HtmlEncoder padrão do SSR escapa não-ASCII ("á" vira "&#xE1;") — decodifica antes de comparar.
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()).Should().Contain("E-mail ou senha inválidos");
        var hasAuthCookie = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
            && setCookies.Any(c => c.StartsWith("chinamarket.auth=", StringComparison.Ordinal));
        hasAuthCookie.Should().BeFalse();
    }

    [Fact]
    public async Task Admin_logado_acessa_home_e_hangfire_e_logout_remove_o_cookie()
    {
        await using var factory = await CreateFactoryAsync();
        // HandleCookies=true (padrão): o cookie emitido no POST é reutilizado nas próximas requisições.
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using (var login = await PostLoginAsync(client, AdminEmail, AdminPassword))
            login.StatusCode.Should().Be(HttpStatusCode.Found);

        using var home = await client.GetAsync("/");
        home.StatusCode.Should().Be(HttpStatusCode.OK);
        var homeHtml = await home.Content.ReadAsStringAsync();
        homeHtml.Should().Contain(AdminEmail, "o nome do usuário aparece na AppBar");

        using var hangfire = await client.GetAsync("/hangfire");
        hangfire.StatusCode.Should().Be(HttpStatusCode.OK, "Admin passa no HangfireAuthorizationFilter");

        // Logout: POST com o antiforgery token do form "Sair" do MainLayout.
        var logoutFields = ExtractHiddenFields(homeHtml);
        using var logoutContent = new FormUrlEncodedContent(logoutFields);
        using var logout = await client.PostAsync("/Account/Logout", logoutContent);
        logout.StatusCode.Should().Be(HttpStatusCode.Found);
        logout.Headers.TryGetValues("Set-Cookie", out var setCookies).Should().BeTrue();
        setCookies!.Should().Contain(c => c.StartsWith("chinamarket.auth=", StringComparison.Ordinal),
            "o logout expira o cookie de autenticação");

        using var afterLogout = await client.GetAsync("/");
        afterLogout.StatusCode.Should().Be(HttpStatusCode.Found);
        afterLogout.Headers.Location!.ToString().Should().Contain("/Account/Login");
    }
}

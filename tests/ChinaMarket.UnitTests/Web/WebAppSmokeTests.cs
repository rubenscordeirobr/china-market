using System.Net;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ChinaMarket.UnitTests.Web;

/// <summary>
/// Fumaça do bootstrap do Web (spec 00-04): sobe o host real (migrations + Hangfire + Identity)
/// e valida o fluxo anônimo. Postgres: usa <c>ConnectionStrings__Postgres</c>/<c>__Hangfire</c> do
/// ambiente quando presentes (infra do compose/CI, sem senha em código); sem elas, cai no
/// Testcontainers da collection (timescale/timescaledb-ha:pg17, mesma imagem da infra).
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Web")]
public sealed class WebAppSmokeTests(PostgresFixture pg)
{
    private WebApplicationFactory<Program> CreateFactory()
    {
        var pgCs = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres") ?? pg.ConnectionString;
        var hfCs = Environment.GetEnvironmentVariable("ConnectionStrings__Hangfire") ?? pgCs;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Postgres", pgCs);
            b.UseSetting("ConnectionStrings:Hangfire", hfCs);
        });
    }

    [Fact]
    public async Task Get_raiz_anonimo_retorna_302_para_login()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.Location!.ToString().Should().Contain("/Account/Login");
    }

    [Fact]
    public async Task Get_login_anonimo_retorna_200()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/Account/Login");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ChinaMarket");
    }

    [Fact]
    public async Task Get_hangfire_anonimo_nao_autoriza()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/hangfire");

        // Fallback policy → challenge do cookie (302 para login); 401 se o filtro do dashboard responder antes.
        response.StatusCode.Should().BeOneOf(HttpStatusCode.Found, HttpStatusCode.Unauthorized);
    }
}

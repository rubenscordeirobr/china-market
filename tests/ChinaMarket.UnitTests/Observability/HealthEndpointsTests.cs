using System.Net;
using System.Text.Json;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ChinaMarket.UnitTests.Observability;

/// <summary>
/// Health endpoints do Web (spec 00-07): <c>/health/live</c> responde sem dependências e os endpoints
/// <c>/health</c>/<c>/health/ready</c> devolvem o JSON do <c>HealthResponseWriter</c> com os checks
/// nomeados. Postgres segue o padrão do WebAppSmokeTests (env do compose/CI ou Testcontainers).
/// A asserção "tudo Healthy" usa o mesmo gate do 00-06: <c>CHINAMARKET_E2E=1</c> com a infra local
/// no ar e credenciais RabbitMq via user-secrets/env.
/// </summary>
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Web")]
public sealed class HealthEndpointsTests(PostgresFixture pg)
{
    private static bool E2E => Environment.GetEnvironmentVariable("CHINAMARKET_E2E") == "1";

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
    public async Task Get_health_live_retorna_200_anonimo()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("Healthy");
    }

    [Fact]
    public async Task Get_health_retorna_json_com_postgres_redis_rabbitmq_hangfire_self()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = json.RootElement.GetProperty("checks").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()).ToList();
        names.Should().Contain("postgres").And.Contain("redis").And.Contain("rabbitmq")
            .And.Contain("hangfire").And.Contain("self");
    }

    [Fact]
    public async Task Get_health_ready_filtra_pelo_tag_ready_e_exclui_self()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/ready");

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = json.RootElement.GetProperty("checks").EnumerateArray()
            .Select(c => c.GetProperty("name").GetString()).ToList();
        names.Should().Contain("postgres").And.Contain("redis").And.Contain("rabbitmq").And.Contain("hangfire");
        names.Should().NotContain("self", "self só carrega o tag live");
    }

    [Fact]
    public async Task Get_health_com_infra_do_compose_fica_todo_healthy()
    {
        if (!E2E)
            return;

        await using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // O check masstransit-bus só fica Healthy depois de o bus conectar — sondar até o limite.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (true)
        {
            using var response = await client.GetAsync("/health");
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var json = JsonDocument.Parse(body);
                json.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
                json.RootElement.GetProperty("checks").EnumerateArray()
                    .Select(c => c.GetProperty("status").GetString())
                    .Should().OnlyContain(s => s == "Healthy");
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
                response.StatusCode.Should().Be(HttpStatusCode.OK, "esperava /health saudável; corpo: {0}", body);

            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }
}

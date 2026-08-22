using System.Net;
using System.Text;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace ChinaMarket.UnitTests.Fx;

/// <summary>
/// Parser da AwesomeAPI com handler HTTP fake: <c>bid</c> vira decimal invariante e
/// <c>create_date</c> vira <see cref="DateTimeOffset"/> no fuso America/Sao_Paulo (UTC-03:00).
/// </summary>
[Trait("Category", "Fx")]
public sealed class AwesomeApiClientTests
{
    private const string SampleJson = """
        {
          "USDBRL": { "code": "USD", "codein": "BRL", "name": "Dólar Americano/Real Brasileiro", "bid": "5.4321", "ask": "5.4390", "create_date": "2026-08-20 10:15:03" },
          "CNYBRL": { "code": "CNY", "codein": "BRL", "name": "Yuan Chinês/Real Brasileiro", "bid": "0.7512", "ask": "0.7540", "create_date": "2026-08-20 10:15:03" }
        }
        """;

    [Fact]
    public async Task GetLatestAsync_retorna_dois_quotes_com_rate_e_offset_de_brasilia()
    {
        using var handler = new FakeHandler(SampleJson);
        using var http = NewHttp(handler);
        var client = new AwesomeApiClient(http, Options.Create(new FxOptions()));

        var quotes = await client.GetLatestAsync(CancellationToken.None);

        quotes.Should().HaveCount(2);
        var expectedAt = new DateTimeOffset(2026, 8, 20, 10, 15, 3, TimeSpan.FromHours(-3));

        var usd = quotes.Single(q => q.Pair == FxPair.USDBRL);
        usd.Rate.Should().Be(5.4321m);
        usd.QuotedAt.Should().Be(expectedAt);
        usd.QuotedAt.Offset.Should().Be(TimeSpan.FromHours(-3));
        usd.Source.Should().Be("awesomeapi");

        var cny = quotes.Single(q => q.Pair == FxPair.CNYBRL);
        cny.Rate.Should().Be(0.7512m);
        cny.QuotedAt.Should().Be(expectedAt);
    }

    [Fact]
    public async Task GetLatestAsync_sem_pares_reconhecidos_lanca_InvalidOperationException()
    {
        using var handler = new FakeHandler("""{ "EURBRL": { "bid": "6.10", "create_date": "2026-08-20 10:15:03" } }""");
        using var http = NewHttp(handler);
        var client = new AwesomeApiClient(http, Options.Create(new FxOptions()));

        var act = () => client.GetLatestAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*USDBRL/CNYBRL*");
    }

    [Fact]
    public async Task GetLatestAsync_com_token_configurado_envia_token_na_query()
    {
        using var handler = new FakeHandler(SampleJson);
        using var http = NewHttp(handler);
        var client = new AwesomeApiClient(http, Options.Create(new FxOptions { AwesomeApiToken = "tok-123" }));

        await client.GetLatestAsync(CancellationToken.None);

        handler.LastRequestUri.Should().NotBeNull();
        handler.LastRequestUri!.PathAndQuery.Should().Be("/json/last/USD-BRL,CNY-BRL?token=tok-123");
    }

    private static HttpClient NewHttp(FakeHandler handler) =>
        new(handler) { BaseAddress = new Uri("https://economia.awesomeapi.com.br") };

    private sealed class FakeHandler(string json) : HttpMessageHandler
    {
        public Uri? LastRequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}

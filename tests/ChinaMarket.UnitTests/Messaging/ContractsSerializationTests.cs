using System.Text.Json;
using System.Text.Json.Serialization;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using FluentAssertions;
using Xunit;

namespace ChinaMarket.UnitTests.Messaging;

/// <summary>
/// Cada contrato serializa/deserializa com System.Text.Json preservando enums como string
/// (mesmas opções do canal de progresso Redis: Web defaults + JsonStringEnumConverter).
/// </summary>
[Trait("Category", "Messaging")]
public sealed class ContractsSerializationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter() } };

    private static (string Payload, T RoundTripped) RoundTrip<T>(T value) where T : class
    {
        var payload = JsonSerializer.Serialize(value, Json);
        var back = JsonSerializer.Deserialize<T>(payload, Json);
        back.Should().NotBeNull();
        return (payload, back!);
    }

    [Fact]
    public void ScrapeRequested_roundtrip_preserva_enums_como_string()
    {
        var original = new ScrapeRequested(7, PlatformCode.AliExpress, ScrapeJobType.SupplierCatalog,
            42, ["fone bluetooth", "caixa de som"], Guid.NewGuid(), DateTimeOffset.UtcNow);

        var (payload, back) = RoundTrip(original);

        payload.Should().Contain("\"platform\":\"AliExpress\"").And.Contain("\"jobType\":\"SupplierCatalog\"");
        back.Should().BeEquivalentTo(original);
    }

    [Fact]
    public void PurchaseRequested_roundtrip_preserva_enums_como_string()
    {
        var original = new PurchaseRequested(Guid.NewGuid(), PlatformCode.Rakumart, DateTimeOffset.UtcNow);

        var (payload, back) = RoundTrip(original);

        payload.Should().Contain("\"platform\":\"Rakumart\"");
        back.Should().BeEquivalentTo(original);
    }

    [Fact]
    public void CheckoutApproved_e_PurchaseResumed_roundtrip_sem_perda()
    {
        var approved = new CheckoutApproved(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var resumed = new PurchaseResumed(Guid.NewGuid(), null, DateTimeOffset.UtcNow);

        RoundTrip(approved).RoundTripped.Should().BeEquivalentTo(approved);
        RoundTrip(resumed).RoundTripped.Should().BeEquivalentTo(resumed);
    }

    [Fact]
    public void MatchRequested_roundtrip_sem_perda()
    {
        var original = new MatchRequested(123456789012345, Guid.NewGuid());

        RoundTrip(original).RoundTripped.Should().BeEquivalentTo(original);
    }

    [Fact]
    public void OrderStepChanged_roundtrip_preserva_enums_como_string()
    {
        var original = new OrderStepChanged(Guid.NewGuid(), PurchaseStep.AddedToCart, EventStatus.Warn,
            OrderStatus.AwaitingHuman, "preço divergente", "https://blob.local/evidence/1.png", DateTimeOffset.UtcNow);

        var (payload, back) = RoundTrip(original);

        payload.Should().Contain("\"step\":\"AddedToCart\"")
            .And.Contain("\"status\":\"Warn\"")
            .And.Contain("\"orderStatus\":\"AwaitingHuman\"");
        back.Should().BeEquivalentTo(original);
    }

    [Fact]
    public void ScrapeRunUpdated_roundtrip_preserva_enums_como_string()
    {
        var original = new ScrapeRunUpdated(99, 7, PlatformCode.Shopee, ScrapeRunStatus.Blocked,
            120, 3, 2, DateTimeOffset.UtcNow);

        var (payload, back) = RoundTrip(original);

        payload.Should().Contain("\"platform\":\"Shopee\"").And.Contain("\"status\":\"Blocked\"");
        back.Should().BeEquivalentTo(original);
    }
}

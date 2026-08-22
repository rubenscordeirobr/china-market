using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Messaging.Contracts;
using ChinaMarket.Core.Realtime;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

namespace ChinaMarket.UnitTests.Messaging;

/// <summary>
/// Round-trip real do canal de progresso: publica em um Redis efêmero (Testcontainers) e
/// compara o payload recebido pelo assinante (JSON com enums como string).
/// </summary>
[Trait("Category", "Messaging")]
public sealed class RedisProgressRoundTripTests : IAsyncLifetime
{
    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7-alpine").Build();
    private ConnectionMultiplexer? _mux;

    public async Task InitializeAsync()
    {
        await _redis.StartAsync();
        _mux = await ConnectionMultiplexer.ConnectAsync(_redis.GetConnectionString());
    }

    public async Task DisposeAsync()
    {
        _mux?.Dispose();
        await _redis.DisposeAsync();
    }

    [Fact]
    public async Task OrderStepChanged_publicado_chega_ao_assinante_com_payload_equivalente()
    {
        var publisher = new RedisProgressPublisher(_mux!, NullLogger<RedisProgressPublisher>.Instance);
        var subscriber = new RedisProgressSubscriber(_mux!, NullLogger<RedisProgressSubscriber>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = new TaskCompletionSource<OrderStepChanged>(TaskCreationOptions.RunContinuationsAsynchronously);

        await subscriber.SubscribeAsync<OrderStepChanged>(ProgressChannels.Orders,
            (e, _) => { received.TrySetResult(e); return Task.CompletedTask; }, cts.Token);

        var original = new OrderStepChanged(Guid.NewGuid(), PurchaseStep.AddedToCart, EventStatus.Ok,
            OrderStatus.AddedToCart, "3 itens no carrinho", "https://blob.local/evidence/cart.png", DateTimeOffset.UtcNow);
        await publisher.PublishAsync(ProgressChannels.Orders, original, cts.Token);

        var actual = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        actual.Should().BeEquivalentTo(original);
    }

    [Fact]
    public async Task ScrapeRunUpdated_publicado_chega_ao_assinante_com_payload_equivalente()
    {
        var publisher = new RedisProgressPublisher(_mux!, NullLogger<RedisProgressPublisher>.Instance);
        var subscriber = new RedisProgressSubscriber(_mux!, NullLogger<RedisProgressSubscriber>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var received = new TaskCompletionSource<ScrapeRunUpdated>(TaskCreationOptions.RunContinuationsAsynchronously);

        await subscriber.SubscribeAsync<ScrapeRunUpdated>(ProgressChannels.Scrapes,
            (e, _) => { received.TrySetResult(e); return Task.CompletedTask; }, cts.Token);

        var original = new ScrapeRunUpdated(1234, 7, PlatformCode.MercadoLivre, ScrapeRunStatus.Running,
            37, 1, 0, DateTimeOffset.UtcNow);
        await publisher.PublishAsync(ProgressChannels.Scrapes, original, cts.Token);

        var actual = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        actual.Should().BeEquivalentTo(original);
    }

    [Fact]
    public async Task Cancelamento_do_token_desfaz_a_assinatura()
    {
        var publisher = new RedisProgressPublisher(_mux!, NullLogger<RedisProgressPublisher>.Instance);
        var subscriber = new RedisProgressSubscriber(_mux!, NullLogger<RedisProgressSubscriber>.Instance);
        using var cts = new CancellationTokenSource();
        var count = 0;

        await subscriber.SubscribeAsync<OrderStepChanged>(ProgressChannels.Orders,
            (_, _) => { Interlocked.Increment(ref count); return Task.CompletedTask; }, cts.Token);

        await cts.CancelAsync();
        // Após cancelar, publicações não devem mais chegar ao handler.
        await publisher.PublishAsync(ProgressChannels.Orders, new OrderStepChanged(
            Guid.NewGuid(), PurchaseStep.Queued, EventStatus.Ok, OrderStatus.Queued, null, null, DateTimeOffset.UtcNow));
        await Task.Delay(500);

        count.Should().Be(0);
    }
}

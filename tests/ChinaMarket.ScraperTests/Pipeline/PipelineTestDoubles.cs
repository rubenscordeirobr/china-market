using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ChinaMarket.Core.Enums;
using ChinaMarket.Core.Fx;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Scraping.Core.Fingerprints;
using ChinaMarket.Scraping.Core.Sessions;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using NSubstitute;

namespace ChinaMarket.ScraperTests.Pipeline;

/// <summary>Relógio manual (o CPM não traz Microsoft.Extensions.TimeProvider.Testing).</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    /// <summary>Instante corrente (ajustável pelo teste).</summary>
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Publisher de progresso que captura em memória (canal, mensagem).</summary>
public sealed class CapturingProgressPublisher : IProgressPublisher
{
    /// <summary>Mensagens publicadas na ordem.</summary>
    public ConcurrentQueue<(string Channel, object Message)> Published { get; } = [];

    public Task PublishAsync<T>(string channel, T message, CancellationToken ct = default) where T : class
    {
        Published.Enqueue((channel, message));
        return Task.CompletedTask;
    }
}

/// <summary>SessionManager fake: lease com IBrowserContext substituto; registra releases.</summary>
public sealed class FakeSessionManager : ISessionManager
{
    /// <summary>Exceção a lançar no acquire (cenário 9 — sem proxy).</summary>
    public Exception? ThrowOnAcquire { get; set; }

    /// <summary>Quantidade de acquires efetuados.</summary>
    public int AcquireCount => _acquireCount;

    private int _acquireCount;

    /// <summary>Último lease emprestado.</summary>
    public BotSessionLease? LastLease { get; private set; }

    /// <summary>Releases registrados na ordem.</summary>
    public List<(BotSessionLease Lease, SessionOutcome Outcome)> Releases { get; } = [];

    public Task<BotSessionLease> AcquireAsync(PlatformCode platform, SessionPurpose purpose, CancellationToken ct)
    {
        Interlocked.Increment(ref _acquireCount);
        if (ThrowOnAcquire is { } ex)
            throw ex;
        LastLease = new BotSessionLease
        {
            SessionId = Guid.NewGuid(),
            Platform = platform,
            Fingerprint = new BrowserFingerprint("test", "UA", 1280, 800, 1, "Win32", 8, 8, "v", "r", ["pt-BR"]),
            Context = Substitute.For<IBrowserContext>(),
        };
        return Task.FromResult(LastLease);
    }

    public Task ReleaseAsync(BotSessionLease lease, SessionOutcome outcome, CancellationToken ct)
    {
        Releases.Add((lease, outcome));
        return Task.CompletedTask;
    }
}

/// <summary>Scraper Rakumart programável (IAsyncEnumerable definido pelo teste).</summary>
public sealed class FakeRakumartScraper : IRakumartScraper
{
    /// <summary>Fonte dos itens; default vazio.</summary>
    public Func<ScrapeContext, CancellationToken, IAsyncEnumerable<SupplierProductDto>> Source { get; set; } =
        (_, _) => Empty();

    /// <summary>Execuções de <see cref="ScrapeAsync"/>.</summary>
    public int Invocations => _invocations;

    private int _invocations;

    public PlatformCode Platform => PlatformCode.Rakumart;

    public IAsyncEnumerable<SupplierProductDto> ScrapeAsync(ScrapeContext ctx, CancellationToken ct)
    {
        Interlocked.Increment(ref _invocations);
        return Source(ctx, ct);
    }

    private static async IAsyncEnumerable<SupplierProductDto> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }
}

/// <summary>Scraper AliExpress fake (não usado nos cenários; o resolver exige a dependência).</summary>
public sealed class FakeAliExpressScraper : IAliExpressScraper
{
    public PlatformCode Platform => PlatformCode.AliExpress;

    public IAsyncEnumerable<SupplierProductDto> ScrapeAsync(ScrapeContext ctx, CancellationToken ct) =>
        throw new NotSupportedException("não usado nos testes do pipeline");
}

/// <summary>Câmbio fake (CNY→BRL fixo) para o <c>SupplierUpsertService</c>.</summary>
public sealed class FakeFxRateProvider : IFxRateProvider
{
    public Task<FxRateSnapshot> GetAsync(Currency currency, CancellationToken ct = default) =>
        Task.FromResult(new FxRateSnapshot(FxPair.CNYBRL, 0.75m, DateTimeOffset.UtcNow, "test"));

    public Task SetAsync(FxRateSnapshot snapshot, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Lifetime fake para o cancelamento gracioso (cenário 8 — SIGTERM).</summary>
public sealed class FakeHostLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    public CancellationToken ApplicationStarted => CancellationToken.None;

    public CancellationToken ApplicationStopping => _stopping.Token;

    public CancellationToken ApplicationStopped => _stopping.Token;

    public void StopApplication() => _stopping.Cancel();

    public void Dispose() => _stopping.Dispose();
}

/// <summary>Helpers de dados dos testes do pipeline.</summary>
public static class PipelineTestData
{
    /// <summary>DTO mínimo válido do Rakumart (BRL — dispensa câmbio).</summary>
    public static SupplierProductDto Dto(string externalId) => new(
        PlatformCode.Rakumart,
        externalId,
        $"https://www.rakumart.com.br/product/{externalId}",
        $"Produto {externalId}",
        Currency.BRL,
        10.50m,
        PriceTiers: [],
        Moq: 1,
        WeightKg: null,
        ImageUrl: null,
        Images: [],
        Variants: [],
        Seller: null,
        SoldCount: null,
        ShippingEstimateBrl: null,
        InStock: true,
        Attributes: new JsonObject(),
        CapturedAt: DateTimeOffset.UtcNow);

    /// <summary>Espera uma condição assíncrona virar verdadeira (polling).</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var limit = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTimeOffset.UtcNow < limit)
        {
            if (await condition())
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException("condição não satisfeita no tempo limite");
    }
}

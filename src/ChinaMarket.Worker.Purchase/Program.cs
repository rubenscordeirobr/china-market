using ChinaMarket.Core.Data;
using ChinaMarket.Core.Messaging;
using ChinaMarket.Core.Observability;
using ChinaMarket.Core.Realtime;
using ChinaMarket.Worker.Purchase.Consumers;
using MassTransit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog((sp, lc) => lc.ConfigureChinaMarketSerilog(builder.Configuration, sp, "ChinaMarket.Worker.Purchase"));
builder.Services.AddChinaMarketTelemetry(builder.Configuration, "chinamarket-worker-purchase", isWeb: false);

var pgCs = builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres ausente");
builder.Services.AddChinaMarketData(pgCs);
// Anel de chaves compartilhado com o Web (spec 01-02): decifra o storageState cifrado por qualquer processo.
builder.Services.AddDataProtection().SetApplicationName("ChinaMarket").PersistKeysToDbContext<AppDbContext>();
builder.Services.AddChinaMarketRedis(builder.Configuration);
builder.Services.AddChinaMarketMassTransit(builder.Configuration, x =>
{
    // Os três consumers compartilham a fila `purchase` (prefetch 1, x-max-priority=10).
    x.AddConsumer<PurchaseRequestedConsumer, PurchaseRequestedConsumerDefinition>();
    x.AddConsumer<CheckoutApprovedConsumer, CheckoutApprovedConsumerDefinition>();
    x.AddConsumer<PurchaseResumedConsumer, PurchaseResumedConsumerDefinition>();
});

// Health sem HTTP (spec 00-07): o MassTransit acrescenta o check do bus; o publisher loga a cada 60 s
builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"]);
builder.Services.Configure<HealthCheckPublisherOptions>(o =>
{
    o.Delay = TimeSpan.FromSeconds(10);
    o.Period = TimeSpan.FromSeconds(60);
});
builder.Services.AddSingleton<IHealthCheckPublisher, LoggingHealthCheckPublisher>();

var host = builder.Build();
await host.RunAsync();

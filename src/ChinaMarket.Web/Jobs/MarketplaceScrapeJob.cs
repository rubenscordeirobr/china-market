using ChinaMarket.Core.Data;
using ChinaMarket.Core.Enums;
using Hangfire;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Web.Jobs;

/// <summary>
/// Job recorrente (a cada 12 h): espelho do <see cref="SupplierScrapeJob"/> para os
/// <c>scrape_job</c> habilitados de marketplaces (Mercado Livre/Shopee).
/// </summary>
public sealed class MarketplaceScrapeJob(IDbContextFactory<AppDbContext> factory, IPublishEndpoint bus, ILogger<MarketplaceScrapeJob> log)
{
    /// <summary>Id do job recorrente no Hangfire.</summary>
    public const string JobId = "scrape-marketplaces";

    /// <summary>Publica os comandos de varredura de marketplaces.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 300)]
    public Task ExecuteAsync(CancellationToken ct) => ScrapeJobPublisher.PublishAsync(factory, bus, log, PlatformRole.Marketplace, ct);
}

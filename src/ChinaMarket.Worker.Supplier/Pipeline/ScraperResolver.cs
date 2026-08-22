using ChinaMarket.Core.Enums;
using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Worker.Supplier.Scrapers.AliExpress;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;
using ChinaMarket.Worker.Supplier.Scrapers.Rakumart;

namespace ChinaMarket.Worker.Supplier.Pipeline;

/// <summary>Resolve o scraper concreto da plataforma pedida pela mensagem (spec 01-05).</summary>
/// <param name="rakumart">Scraper do Rakumart (01-03).</param>
/// <param name="ali">Scraper do AliExpress (01-04).</param>
public sealed class ScraperResolver(IRakumartScraper rakumart, IAliExpressScraper ali)
{
    /// <summary>Scraper da plataforma; plataformas de marketplace não são atendidas por este worker.</summary>
    public IScraper<SupplierProductDto> For(PlatformCode p) => p switch
    {
        PlatformCode.Rakumart => rakumart,
        PlatformCode.AliExpress => ali,
        _ => throw new NotSupportedException($"Worker.Supplier não atende {p}"),
    };
}

using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;

namespace ChinaMarket.Worker.Supplier.Scrapers.Rakumart;

/// <summary>Scraper do Rakumart (rakumart.com.br) — consumido pelo worker no 01-05.</summary>
public interface IRakumartScraper : IScraper<SupplierProductDto>;

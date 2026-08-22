using ChinaMarket.Scraping.Core.Abstractions;
using ChinaMarket.Worker.Supplier.Scrapers.Dtos;

namespace ChinaMarket.Worker.Supplier.Scrapers.AliExpress;

/// <summary>Scraper do AliExpress (pt.aliexpress.com) — consumido pelo worker no 01-05.</summary>
public interface IAliExpressScraper : IScraper<SupplierProductDto>;

namespace ChinaMarket.Core.Enums;

/// <summary>Tipo de job de scraping agendado (<c>scrape_job</c>). Persistido como texto.</summary>
public enum ScrapeJobType
{
    /// <summary>Varredura de catálogo de fornecedor (Rakumart/AliExpress).</summary>
    SupplierCatalog,

    /// <summary>Busca em marketplace (Mercado Livre/Shopee).</summary>
    MarketplaceSearch,

    /// <summary>Teste de fumaça: abre uma página real para validar seletores.</summary>
    SmokeTest,
}

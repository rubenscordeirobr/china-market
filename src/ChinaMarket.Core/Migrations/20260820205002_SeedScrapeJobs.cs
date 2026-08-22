using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChinaMarket.Core.Migrations
{
    /// <summary>
    /// Seed dos 4 <c>scrape_job</c> iniciais (spec 00-08 §7): só o Rakumart nasce habilitado;
    /// AliExpress liga na fase 01 e os marketplaces na fase 02. Ids fixos 1–4 + setval para 100.
    /// </summary>
    public partial class SeedScrapeJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "scrape_job",
                columns: ["id", "job_type", "platform_id", "category_id", "cron", "params", "enabled"],
                values: new object[,]
                {
                    { 1, "SupplierCatalog",   (short)1, 3, "0 */6 * * *",  "{\"maxPages\":5}",  true  },  // Rakumart / Fones TWS
                    { 2, "SupplierCatalog",   (short)2, 3, "0 */6 * * *",  "{\"maxPages\":5}",  false },  // AliExpress (liga na fase 01)
                    { 3, "MarketplaceSearch", (short)3, 3, "0 */12 * * *", "{\"topN\":30}",     false },  // Mercado Livre (fase 02)
                    { 4, "MarketplaceSearch", (short)4, 3, "0 */12 * * *", "{\"topN\":30}",     false },  // Shopee (fase 02)
                });
            migrationBuilder.Sql("SELECT setval(pg_get_serial_sequence('scrape_job','id'), 100);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "scrape_job",
                keyColumn: "id",
                keyValues: new object[] { 1, 2, 3, 4 });
        }
    }
}

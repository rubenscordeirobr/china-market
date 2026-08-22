using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ChinaMarket.Core.Migrations
{
    /// <summary>
    /// Política de retenção de <c>price_history</c> (spec 01-06, arquitetura §7): chunks mais velhos
    /// que 365 dias são descartados pelo TimescaleDB. A migration documenta o padrão para ambientes
    /// que nunca rodam o <c>PriceHistoryMaintenanceJob</c>; o job reaplica o valor configurado em
    /// <c>Retention:PriceHistoryRetentionDays</c> (idempotente via <c>if_not_exists</c>).
    /// Sem mudança de modelo EF — apenas SQL.
    /// </summary>
    public partial class PriceHistoryRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "SELECT add_retention_policy('price_history', INTERVAL '365 days', if_not_exists => TRUE);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "SELECT remove_retention_policy('price_history', if_exists => TRUE);");
        }
    }
}

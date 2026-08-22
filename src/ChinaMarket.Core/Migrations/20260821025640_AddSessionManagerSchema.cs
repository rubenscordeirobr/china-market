using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ChinaMarket.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionManagerSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_bot_session_platform_accounts_platform_account_id",
                table: "bot_session");

            migrationBuilder.AddColumn<string>(
                name: "password_encrypted",
                table: "proxy",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "username",
                table: "proxy",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "platform_account_id",
                table: "bot_session",
                type: "integer",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AddColumn<string>(
                name: "platform",
                table: "bot_session",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "data_protection_key",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    friendly_name = table.Column<string>(type: "text", nullable: true),
                    xml = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_data_protection_key", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_proxy_host_port",
                table: "proxy",
                columns: new[] { "host", "port" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_bot_session_platform_accounts_platform_account_id",
                table: "bot_session",
                column: "platform_account_id",
                principalTable: "platform_account",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_bot_session_platform_accounts_platform_account_id",
                table: "bot_session");

            migrationBuilder.DropTable(
                name: "data_protection_key");

            migrationBuilder.DropIndex(
                name: "ix_proxy_host_port",
                table: "proxy");

            migrationBuilder.DropColumn(
                name: "password_encrypted",
                table: "proxy");

            migrationBuilder.DropColumn(
                name: "username",
                table: "proxy");

            migrationBuilder.DropColumn(
                name: "platform",
                table: "bot_session");

            migrationBuilder.AlterColumn<int>(
                name: "platform_account_id",
                table: "bot_session",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "fk_bot_session_platform_accounts_platform_account_id",
                table: "bot_session",
                column: "platform_account_id",
                principalTable: "platform_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}

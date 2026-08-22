using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pgvector;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace ChinaMarket.Core.Migrations
{
    /// <inheritdoc />
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pgcrypto", ",,")
                .Annotation("Npgsql:PostgresExtension:timescaledb", ",,")
                .Annotation("Npgsql:PostgresExtension:vector", ",,");

            migrationBuilder.CreateTable(
                name: "app_role",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_role", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "app_user",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: true),
                    security_stamp = table.Column<string>(type: "text", nullable: true),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true),
                    phone_number = table.Column<string>(type: "text", nullable: true),
                    phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    access_failed_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_user", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "category",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    group = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    keywords = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_category", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "fx_rate",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    pair = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false),
                    rate = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                    source = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fx_rate", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "platform",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    base_url = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_platform", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "price_history",
                columns: table => new
                {
                    entity_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    entity_id = table.Column<long>(type: "bigint", nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    price = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    price_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    fx_rate = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: true),
                    sold_count = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_price_history", x => new { x.entity_type, x.entity_id, x.captured_at });
                });

            // TimescaleDB: converte price_history em hypertable com compressão após 30 dias (§2.2).
            // O Down não precisa de passo extra: DROP TABLE price_history remove a hypertable e as policies.
            migrationBuilder.Sql("SELECT create_hypertable('price_history', 'captured_at', chunk_time_interval => INTERVAL '7 days');");
            migrationBuilder.Sql("ALTER TABLE price_history SET (timescaledb.compress, timescaledb.compress_segmentby = 'entity_type, entity_id');");
            migrationBuilder.Sql("SELECT add_compression_policy('price_history', INTERVAL '30 days');");

            migrationBuilder.CreateTable(
                name: "proxy",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    host = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    port = table.Column<int>(type: "integer", nullable: false),
                    type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    country = table.Column<string>(type: "character(2)", fixedLength: true, maxLength: 2, nullable: false),
                    health_score = table.Column<int>(type: "integer", nullable: false),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    banned_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_proxy", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tax_rule",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    uf = table.Column<string>(type: "character(2)", fixedLength: true, maxLength: 2, nullable: false),
                    import_duty_pct = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    icms_pct = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    de_minimis_usd = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    valid_from = table.Column<DateOnly>(type: "date", nullable: false),
                    valid_to = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tax_rule", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "app_role_claim",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_role_claim", x => x.id);
                    table.ForeignKey(
                        name: "fk_app_role_claim_app_role_role_id",
                        column: x => x.role_id,
                        principalTable: "app_role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "app_user_claim",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_user_claim", x => x.id);
                    table.ForeignKey(
                        name: "fk_app_user_claim_app_user_user_id",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "app_user_login",
                columns: table => new
                {
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    provider_key = table.Column<string>(type: "text", nullable: false),
                    provider_display_name = table.Column<string>(type: "text", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_user_login", x => new { x.login_provider, x.provider_key });
                    table.ForeignKey(
                        name: "fk_app_user_login_app_user_user_id",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "app_user_role",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_user_role", x => new { x.user_id, x.role_id });
                    table.ForeignKey(
                        name: "fk_app_user_role_app_role_role_id",
                        column: x => x.role_id,
                        principalTable: "app_role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_app_user_role_app_user_user_id",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "app_user_token",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app_user_token", x => new { x.user_id, x.login_provider, x.name });
                    table.ForeignKey(
                        name: "fk_app_user_token_app_user_user_id",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "fee_rule",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    listing_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    commission_pct = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: false),
                    fixed_fee_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    fixed_fee_max_price_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: true),
                    valid_from = table.Column<DateOnly>(type: "date", nullable: false),
                    valid_to = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fee_rule", x => x.id);
                    table.ForeignKey(
                        name: "fk_fee_rule_platforms_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "platform_account",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    login_encrypted = table.Column<string>(type: "text", nullable: false),
                    secret_ref = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    last_login_ok = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_platform_account", x => x.id);
                    table.ForeignKey(
                        name: "fk_platform_account_platforms_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "scrape_job",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    job_type = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    category_id = table.Column<int>(type: "integer", nullable: true),
                    cron = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    @params = table.Column<JsonDocument>(name: "params", type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    enabled = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_scrape_job", x => x.id);
                    table.ForeignKey(
                        name: "fk_scrape_job_category_category_id",
                        column: x => x.category_id,
                        principalTable: "category",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_scrape_job_platform_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "seller",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    name = table.Column<string>(type: "text", nullable: true),
                    rating = table.Column<decimal>(type: "numeric(3,2)", precision: 3, scale: 2, nullable: true),
                    reviews_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    sales_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    score = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_seller", x => x.id);
                    table.ForeignKey(
                        name: "fk_seller_platform_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "bot_session",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    platform_account_id = table.Column<int>(type: "integer", nullable: false),
                    proxy_id = table.Column<int>(type: "integer", nullable: true),
                    storage_state_encrypted = table.Column<string>(type: "text", nullable: true),
                    fingerprint = table.Column<JsonDocument>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    requests_count = table.Column<int>(type: "integer", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bot_session", x => x.id);
                    table.ForeignKey(
                        name: "fk_bot_session_platform_accounts_platform_account_id",
                        column: x => x.platform_account_id,
                        principalTable: "platform_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_bot_session_proxies_proxy_id",
                        column: x => x.proxy_id,
                        principalTable: "proxy",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "scrape_run",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    scrape_job_id = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    items_found = table.Column<int>(type: "integer", nullable: false),
                    items_failed = table.Column<int>(type: "integer", nullable: false),
                    blocks_detected = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_scrape_run", x => x.id);
                    table.ForeignKey(
                        name: "fk_scrape_run_scrape_job_scrape_job_id",
                        column: x => x.scrape_job_id,
                        principalTable: "scrape_job",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "marketplace_listing",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    seller_id = table.Column<long>(type: "bigint", nullable: true),
                    external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    url = table.Column<string>(type: "text", nullable: false),
                    title_raw = table.Column<string>(type: "text", nullable: false),
                    title_normalized = table.Column<string>(type: "text", nullable: false),
                    title_embedding = table.Column<Vector>(type: "vector(1536)", nullable: true),
                    attributes = table.Column<JsonDocument>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    current_price_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    sold_count = table.Column<int>(type: "integer", nullable: true),
                    rating = table.Column<decimal>(type: "numeric(3,2)", precision: 3, scale: 2, nullable: true),
                    free_shipping = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    listing_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    image_url = table.Column<string>(type: "text", nullable: true),
                    last_scraped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_marketplace_listing", x => x.id);
                    table.ForeignKey(
                        name: "fk_marketplace_listing_platforms_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_marketplace_listing_sellers_seller_id",
                        column: x => x.seller_id,
                        principalTable: "seller",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "supplier_product",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    category_id = table.Column<int>(type: "integer", nullable: true),
                    seller_id = table.Column<long>(type: "bigint", nullable: true),
                    external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    url = table.Column<string>(type: "text", nullable: false),
                    title_raw = table.Column<string>(type: "text", nullable: false),
                    title_normalized = table.Column<string>(type: "text", nullable: false),
                    title_embedding = table.Column<Vector>(type: "vector(1536)", nullable: true),
                    attributes = table.Column<JsonDocument>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    moq = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    current_price_orig = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    shipping_estimate_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: true),
                    weight_kg = table.Column<decimal>(type: "numeric(8,3)", precision: 8, scale: 3, nullable: true),
                    image_url = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    last_scraped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_supplier_product", x => x.id);
                    table.ForeignKey(
                        name: "fk_supplier_product_category_category_id",
                        column: x => x.category_id,
                        principalTable: "category",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_supplier_product_platform_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_supplier_product_seller_seller_id",
                        column: x => x.seller_id,
                        principalTable: "seller",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "product_match",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_product_id = table.Column<long>(type: "bigint", nullable: false),
                    marketplace_listing_id = table.Column<long>(type: "bigint", nullable: false),
                    similarity_score = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: false),
                    llm_confidence = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: true),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    method = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    llm_rationale = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    reviewed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_product_match", x => x.id);
                    table.CheckConstraint("ck_product_match_status", "status IN ('Auto','Confirmed','Rejected','Review')");
                    table.ForeignKey(
                        name: "fk_product_match_marketplace_listing_marketplace_listing_id",
                        column: x => x.marketplace_listing_id,
                        principalTable: "marketplace_listing",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_product_match_supplier_products_supplier_product_id",
                        column: x => x.supplier_product_id,
                        principalTable: "supplier_product",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "product_variant",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    supplier_product_id = table.Column<long>(type: "bigint", nullable: false),
                    sku = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    options = table.Column<JsonDocument>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    price_orig = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    stock = table.Column<int>(type: "integer", nullable: true),
                    selector_hint = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_product_variant", x => x.id);
                    table.ForeignKey(
                        name: "fk_product_variant_supplier_products_supplier_product_id",
                        column: x => x.supplier_product_id,
                        principalTable: "supplier_product",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "match_label",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    product_match_id = table.Column<long>(type: "bigint", nullable: false),
                    label = table.Column<bool>(type: "boolean", nullable: false),
                    labeled_by = table.Column<Guid>(type: "uuid", nullable: false),
                    features = table.Column<JsonDocument>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_match_label", x => x.id);
                    table.ForeignKey(
                        name: "fk_match_label_product_matches_product_match_id",
                        column: x => x.product_match_id,
                        principalTable: "product_match",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "opportunity",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    product_match_id = table.Column<long>(type: "bigint", nullable: false),
                    cost_unit_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    landed_cost_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    sell_price_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    marketplace_fee_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    net_margin_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    margin_pct = table.Column<decimal>(type: "numeric(6,2)", precision: 6, scale: 2, nullable: false),
                    demand_score = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    opportunity_score = table.Column<decimal>(type: "numeric(5,2)", precision: 5, scale: 2, nullable: true),
                    computed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_opportunity", x => x.id);
                    table.ForeignKey(
                        name: "fk_opportunity_product_matches_product_match_id",
                        column: x => x.product_match_id,
                        principalTable: "product_match",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "purchase_order",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    opportunity_id = table.Column<long>(type: "bigint", nullable: false),
                    platform_id = table.Column<short>(type: "smallint", nullable: false),
                    status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    requested_qty = table.Column<int>(type: "integer", nullable: false),
                    est_total_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    fx_rate_locked = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                    idempotency_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_order", x => x.id);
                    table.CheckConstraint("ck_purchase_order_qty", "requested_qty > 0");
                    table.ForeignKey(
                        name: "fk_purchase_order_asp_net_users_user_id",
                        column: x => x.user_id,
                        principalTable: "app_user",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_order_opportunity_opportunity_id",
                        column: x => x.opportunity_id,
                        principalTable: "opportunity",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_order_platform_platform_id",
                        column: x => x.platform_id,
                        principalTable: "platform",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "purchase_event",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    purchase_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    step = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    status = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    message = table.Column<string>(type: "text", nullable: true),
                    screenshot_url = table.Column<string>(type: "text", nullable: true),
                    payload = table.Column<JsonDocument>(type: "jsonb", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_event", x => x.id);
                    table.ForeignKey(
                        name: "fk_purchase_event_purchase_orders_purchase_order_id",
                        column: x => x.purchase_order_id,
                        principalTable: "purchase_order",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "purchase_order_item",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    purchase_order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_variant_id = table.Column<long>(type: "bigint", nullable: false),
                    qty = table.Column<int>(type: "integer", nullable: false),
                    unit_price_orig = table.Column<decimal>(type: "numeric(12,4)", precision: 12, scale: 4, nullable: false),
                    unit_price_brl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_purchase_order_item", x => x.id);
                    table.ForeignKey(
                        name: "fk_purchase_order_item_product_variant_product_variant_id",
                        column: x => x.product_variant_id,
                        principalTable: "product_variant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_purchase_order_item_purchase_order_purchase_order_id",
                        column: x => x.purchase_order_id,
                        principalTable: "purchase_order",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "category",
                columns: new[] { "id", "group", "keywords", "name" },
                values: new object[,]
                {
                    { 1, "MobileAcc", "[\"capinha\",\"capa celular\",\"pel\\u00EDcula\",\"screen protector\",\"phone case\",\"\\u624B\\u673A\\u58F3\"]", "Capinhas e películas" },
                    { 2, "MobileAcc", "[\"carregador turbo\",\"cabo usb-c\",\"cabo lightning\",\"fast charger\",\"type-c cable\"]", "Carregadores e cabos" },
                    { 3, "MobileAcc", "[\"fone bluetooth\",\"fone tws\",\"earbuds\",\"wireless earphone\",\"\\u84DD\\u7259\\u8033\\u673A\"]", "Fones TWS" },
                    { 4, "MobileAcc", "[\"power bank\",\"bateria port\\u00E1til\",\"carregador port\\u00E1til\",\"10000mah\",\"20000mah\"]", "Power banks" },
                    { 5, "MobileAcc", "[\"suporte celular\",\"anel magn\\u00E9tico\",\"magsafe\",\"phone holder\",\"ring holder\"]", "Suportes e acessórios" },
                    { 6, "HotElectronics", "[\"smartwatch\",\"rel\\u00F3gio inteligente\",\"smart watch\",\"\\u667A\\u80FD\\u624B\\u8868\"]", "Smartwatches" },
                    { 7, "HotElectronics", "[\"drone\",\"drone c\\u00E2mera\",\"e88 pro\",\"quadcopter\",\"\\u65E0\\u4EBA\\u673A\"]", "Drones" },
                    { 8, "HotElectronics", "[\"caixa de som bluetooth\",\"bluetooth speaker\",\"mini speaker\"]", "Caixas de som Bluetooth" },
                    { 9, "HotElectronics", "[\"mini projetor\",\"projetor port\\u00E1til\",\"mini projector\",\"\\u6295\\u5F71\\u4EEA\"]", "Mini projetores" },
                    { 10, "HotElectronics", "[\"suporte veicular\",\"carregador veicular\",\"transmissor fm\",\"car charger\"]", "Gadgets automotivos" }
                });

            migrationBuilder.InsertData(
                table: "platform",
                columns: new[] { "id", "base_url", "code", "role" },
                values: new object[,]
                {
                    { (short)1, "https://www.rakumart.com.br", "Rakumart", "Supplier" },
                    { (short)2, "https://pt.aliexpress.com", "AliExpress", "Supplier" },
                    { (short)3, "https://www.mercadolivre.com.br", "MercadoLivre", "Marketplace" },
                    { (short)4, "https://shopee.com.br", "Shopee", "Marketplace" }
                });

            migrationBuilder.CreateIndex(
                name: "RoleNameIndex",
                table: "app_role",
                column: "normalized_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_app_role_claim_role_id",
                table: "app_role_claim",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                table: "app_user",
                column: "normalized_email");

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                table: "app_user",
                column: "normalized_user_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_app_user_claim_user_id",
                table: "app_user_claim",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_app_user_login_user_id",
                table: "app_user_login",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_app_user_role_role_id",
                table: "app_user_role",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_bot_session_platform_account_id",
                table: "bot_session",
                column: "platform_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_bot_session_proxy_id",
                table: "bot_session",
                column: "proxy_id");

            migrationBuilder.CreateIndex(
                name: "ix_fee_rule_platform_id_valid_from",
                table: "fee_rule",
                columns: new[] { "platform_id", "valid_from" });

            migrationBuilder.CreateIndex(
                name: "ix_fx_rate_pair_captured_at",
                table: "fx_rate",
                columns: new[] { "pair", "captured_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_listing_embedding",
                table: "marketplace_listing",
                column: "title_embedding")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_marketplace_listing_platform_id_external_id",
                table: "marketplace_listing",
                columns: new[] { "platform_id", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_marketplace_listing_seller_id",
                table: "marketplace_listing",
                column: "seller_id");

            migrationBuilder.CreateIndex(
                name: "ix_match_label_product_match_id",
                table: "match_label",
                column: "product_match_id");

            migrationBuilder.CreateIndex(
                name: "ix_opportunity_product_match_id",
                table: "opportunity",
                column: "product_match_id");

            migrationBuilder.CreateIndex(
                name: "ix_platform_code",
                table: "platform",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_platform_account_platform_id",
                table: "platform_account",
                column: "platform_id");

            migrationBuilder.CreateIndex(
                name: "ix_price_history_entity",
                table: "price_history",
                columns: new[] { "entity_type", "entity_id", "captured_at" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "ix_product_match_marketplace_listing_id",
                table: "product_match",
                column: "marketplace_listing_id");

            migrationBuilder.CreateIndex(
                name: "ix_product_match_supplier_product_id_marketplace_listing_id",
                table: "product_match",
                columns: new[] { "supplier_product_id", "marketplace_listing_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_product_variant_supplier_product_id",
                table: "product_variant",
                column: "supplier_product_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_event_purchase_order_id_occurred_at",
                table: "purchase_event",
                columns: new[] { "purchase_order_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_idempotency_key",
                table: "purchase_order",
                column: "idempotency_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_opportunity_id",
                table: "purchase_order",
                column: "opportunity_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_platform_id",
                table: "purchase_order",
                column: "platform_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_user_id",
                table: "purchase_order",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_item_product_variant_id",
                table: "purchase_order_item",
                column: "product_variant_id");

            migrationBuilder.CreateIndex(
                name: "ix_purchase_order_item_purchase_order_id",
                table: "purchase_order_item",
                column: "purchase_order_id");

            migrationBuilder.CreateIndex(
                name: "ix_scrape_job_category_id",
                table: "scrape_job",
                column: "category_id");

            migrationBuilder.CreateIndex(
                name: "ix_scrape_job_platform_id",
                table: "scrape_job",
                column: "platform_id");

            migrationBuilder.CreateIndex(
                name: "ix_scrape_run_scrape_job_id",
                table: "scrape_run",
                column: "scrape_job_id");

            migrationBuilder.CreateIndex(
                name: "ix_seller_platform_id_external_id",
                table: "seller",
                columns: new[] { "platform_id", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_supplier_product_category_id",
                table: "supplier_product",
                column: "category_id");

            migrationBuilder.CreateIndex(
                name: "ix_supplier_product_embedding",
                table: "supplier_product",
                column: "title_embedding")
                .Annotation("Npgsql:IndexMethod", "hnsw")
                .Annotation("Npgsql:IndexOperators", new[] { "vector_cosine_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_supplier_product_platform_id_external_id",
                table: "supplier_product",
                columns: new[] { "platform_id", "external_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_supplier_product_seller_id",
                table: "supplier_product",
                column: "seller_id");

            migrationBuilder.CreateIndex(
                name: "ix_tax_rule_uf_valid_from",
                table: "tax_rule",
                columns: new[] { "uf", "valid_from" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "app_role_claim");

            migrationBuilder.DropTable(
                name: "app_user_claim");

            migrationBuilder.DropTable(
                name: "app_user_login");

            migrationBuilder.DropTable(
                name: "app_user_role");

            migrationBuilder.DropTable(
                name: "app_user_token");

            migrationBuilder.DropTable(
                name: "bot_session");

            migrationBuilder.DropTable(
                name: "fee_rule");

            migrationBuilder.DropTable(
                name: "fx_rate");

            migrationBuilder.DropTable(
                name: "match_label");

            migrationBuilder.DropTable(
                name: "price_history");

            migrationBuilder.DropTable(
                name: "purchase_event");

            migrationBuilder.DropTable(
                name: "purchase_order_item");

            migrationBuilder.DropTable(
                name: "scrape_run");

            migrationBuilder.DropTable(
                name: "tax_rule");

            migrationBuilder.DropTable(
                name: "app_role");

            migrationBuilder.DropTable(
                name: "platform_account");

            migrationBuilder.DropTable(
                name: "proxy");

            migrationBuilder.DropTable(
                name: "product_variant");

            migrationBuilder.DropTable(
                name: "purchase_order");

            migrationBuilder.DropTable(
                name: "scrape_job");

            migrationBuilder.DropTable(
                name: "app_user");

            migrationBuilder.DropTable(
                name: "opportunity");

            migrationBuilder.DropTable(
                name: "product_match");

            migrationBuilder.DropTable(
                name: "marketplace_listing");

            migrationBuilder.DropTable(
                name: "supplier_product");

            migrationBuilder.DropTable(
                name: "category");

            migrationBuilder.DropTable(
                name: "seller");

            migrationBuilder.DropTable(
                name: "platform");
        }
    }
}

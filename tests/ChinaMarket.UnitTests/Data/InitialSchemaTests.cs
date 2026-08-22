using ChinaMarket.Core.Data;
using ChinaMarket.UnitTests.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Xunit;

namespace ChinaMarket.UnitTests.Data;

[Collection(nameof(PostgresCollection))]
[Trait("Category", "Data")]
public sealed class InitialSchemaTests(PostgresFixture pg)
{
    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(pg.ConnectionString, n => n.UseVector()).UseSnakeCaseNamingConvention().Options);

    [Fact]
    public async Task Migration_cria_hypertable_e_indice_hnsw()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var hyper = await db.Database.SqlQueryRaw<string>(
            "SELECT hypertable_name AS \"Value\" FROM timescaledb_information.hypertables").ToListAsync();
        hyper.Should().Contain("price_history");

        var idx = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'ix_supplier_product_embedding'").SingleAsync();
        idx.Should().Contain("hnsw").And.Contain("vector_cosine_ops");

        (await db.Platforms.CountAsync()).Should().Be(4);
        (await db.Categories.CountAsync()).Should().Be(10);
    }

    [Fact]
    public async Task Migration_cria_todas_as_tabelas_em_snake_case_sem_prefixo_AspNet()
    {
        await using var db = NewDb();
        await db.Database.MigrateAsync();

        var tables = await db.Database.SqlQueryRaw<string>(
            "SELECT tablename AS \"Value\" FROM pg_tables WHERE schemaname = 'public'").ToListAsync();

        // 21 tabelas de domínio + app_user (Identity estendido) + 6 demais tabelas do Identity.
        string[] expected =
        [
            "platform", "category", "seller", "supplier_product", "product_variant", "marketplace_listing",
            "price_history", "product_match", "match_label", "opportunity", "purchase_order",
            "purchase_order_item", "purchase_event", "platform_account", "proxy", "bot_session",
            "scrape_job", "scrape_run", "fx_rate", "tax_rule", "fee_rule",
            "app_user", "app_role", "app_user_role", "app_user_claim", "app_user_login",
            "app_user_token", "app_role_claim",
        ];
        tables.Should().Contain(expected);
        tables.Should().NotContain(t => t.StartsWith("AspNet", StringComparison.Ordinal));
        tables.Where(t => t != "__EFMigrationsHistory").Should()
            .OnlyContain(t => t.All(ch => !char.IsUpper(ch)));
    }
}

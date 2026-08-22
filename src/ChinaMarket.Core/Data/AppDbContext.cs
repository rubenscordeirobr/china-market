using ChinaMarket.Core.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Core.Data;

/// <summary>
/// Contexto único da aplicação: entidades de domínio (arquitetura §2) + tabelas do Identity.
/// Sempre criado via <c>IDbContextFactory&lt;AppDbContext&gt;</c> (contexto curto por operação).
/// Implementa <see cref="IDataProtectionKeyContext"/> para o anel de chaves compartilhado entre Web e
/// Workers (§4.3): o <c>storage_state</c> cifrado por um processo é decifrável pelos demais.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser, AppRole, Guid>(options), IDataProtectionKeyContext
{
    /// <summary>Anel de chaves do Data Protection persistido no Postgres (tabela <c>data_protection_key</c>).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<Platform> Platforms => Set<Platform>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Seller> Sellers => Set<Seller>();
    public DbSet<SupplierProduct> SupplierProducts => Set<SupplierProduct>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<MarketplaceListing> MarketplaceListings => Set<MarketplaceListing>();
    public DbSet<PriceHistory> PriceHistory => Set<PriceHistory>();
    public DbSet<ProductMatch> ProductMatches => Set<ProductMatch>();
    public DbSet<MatchLabel> MatchLabels => Set<MatchLabel>();
    public DbSet<Opportunity> Opportunities => Set<Opportunity>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderItem> PurchaseOrderItems => Set<PurchaseOrderItem>();
    public DbSet<PurchaseEvent> PurchaseEvents => Set<PurchaseEvent>();
    public DbSet<PlatformAccount> PlatformAccounts => Set<PlatformAccount>();
    public DbSet<Proxy> Proxies => Set<Proxy>();
    public DbSet<BotSession> BotSessions => Set<BotSession>();
    public DbSet<CaptchaRequest> CaptchaRequests => Set<CaptchaRequest>();
    public DbSet<ScrapeJob> ScrapeJobs => Set<ScrapeJob>();
    public DbSet<ScrapeRun> ScrapeRuns => Set<ScrapeRun>();
    public DbSet<FxRate> FxRates => Set<FxRate>();
    public DbSet<TaxRule> TaxRules => Set<TaxRule>();
    public DbSet<FeeRule> FeeRules => Set<FeeRule>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasPostgresExtension("vector");
        builder.HasPostgresExtension("timescaledb");
        builder.HasPostgresExtension("pgcrypto");
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // Tabelas do Identity em snake_case e sem prefixo AspNet
        builder.Entity<AppUser>().ToTable("app_user");
        builder.Entity<AppRole>().ToTable("app_role");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserRole<Guid>>().ToTable("app_user_role");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserClaim<Guid>>().ToTable("app_user_claim");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<Guid>>().ToTable("app_user_login");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>>().ToTable("app_user_token");
        builder.Entity<Microsoft.AspNetCore.Identity.IdentityRoleClaim<Guid>>().ToTable("app_role_claim");

        // Anel de chaves do Data Protection (§4.3) — tabela própria em snake_case singular
        builder.Entity<DataProtectionKey>().ToTable("data_protection_key");
        // .NET 10: passkeys (IdentityUserPasskey) só entram no modelo com opt-in explícito
        // (SchemaVersion = IdentitySchemaVersions.Version3); sem opt-in permanecem as 7 tabelas clássicas.
    }
}

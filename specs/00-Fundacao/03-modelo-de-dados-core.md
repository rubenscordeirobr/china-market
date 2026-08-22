# 03 — Modelo de dados do Core (entidades, AppDbContext, migration inicial, seed)

| Campo | Valor |
|---|---|
| Fase | 00 — Fundação |
| Agente | dotnet-core-data |
| Depende de | 00-01, 00-02 |
| Estimativa | 2d |
| Status | done |

## Objetivo

Implementar em `ChinaMarket.Core` todas as entidades do §2 da arquitetura (19 tabelas do ER + `tax_rule`, `fee_rule`, `match_label`), o `AppDbContext` (que também hospeda as tabelas do Identity — ver 00-05), uma `IEntityTypeConfiguration<T>` por entidade, enums persistidos como string, nomes snake_case, colunas `vector(1536)` com índice HNSW, `price_history` como hypertable TimescaleDB e a migration inicial `InitialSchema` com seed de `platform` e `category` (Grupos 1 e 2 com keywords).

## Contexto (trechos da arquitetura relevantes)

- §2.1 (ER) e §2.2 (DDL): tipos, nullabilidade, uniques `(platform_id, external_id)`, `CHECK` de status, `vector(1536)` + `hnsw (vector_cosine_ops)`, `SELECT create_hypertable('price_history','captured_at')`.
- §2.3: "Todas as alíquotas/comissões ficam em tabela `tax_rule` / `fee_rule` versionada por data, nunca hard-coded."
- §3.2 Estágio 6: "Cada confirmação/rejeição humana vira exemplo rotulado" → `match_label` (agente `matching-ai`: `IMatchLabelSink`).
- §4.2: estados do pedido (`Created … Cancelled`) e §2.2 `purchase_event.step` (Queued … Failed).
- §1.3: `AddDbContextFactory` + `UseNpgsql(cs, npg => npg.UseVector()).UseSnakeCaseNamingConvention()`.
- Agente `dotnet-core-data`: entidades em `Entities/`, configurações em `Data/Configurations/`, sem DataAnnotations; `HasPostgresExtension("vector")` e `("timescaledb")`.

## Escopo — dentro / fora

**Dentro**
- 22 entidades + enums + `AppDbContext` + 22 configurações + `DesignTimeDbContextFactory` + migration `InitialSchema` + seed estático (`HasData`) de `platform` e `category`.
- Testes de integração com Testcontainers validando migration, extensões, hypertable e índice HNSW.

**Fora**
- Identity (`AppUser`/`AppRole` são definidos aqui para o `DbContext` compilar, mas login/seed de usuário ficam em 00-05).
- `MarginCalculator`, `tax_rule`/`fee_rule` com valores reais (fase 02 — aqui só o schema).
- Embeddings reais (fase 03).

## Tarefas (passo a passo, com arquivos e código de referência)

### 1. Estrutura de pastas em `src/ChinaMarket.Core`

```
Entities/            (uma classe por arquivo)
Enums/               PlatformCode, PlatformRole, CategoryGroup, Currency, ProductStatus,
                     ListingType, MatchStatus, MatchMethod, OrderStatus, PurchaseStep,
                     EventStatus, ProxyType, SessionStatus, ScrapeJobType, ScrapeRunStatus,
                     FxPair, PriceEntityType, AccountStatus
Data/AppDbContext.cs
Data/Configurations/*Configuration.cs
Data/DesignTimeDbContextFactory.cs
Data/Seed/PlatformSeed.cs, Data/Seed/CategorySeed.cs
Migrations/
```

### 2. Enums (`Enums/`)

```csharp
namespace ChinaMarket.Core.Enums;

public enum PlatformCode { Rakumart = 1, AliExpress = 2, MercadoLivre = 3, Shopee = 4 }
public enum PlatformRole { Supplier, Marketplace }
public enum CategoryGroup { MobileAcc, HotElectronics }
public enum Currency { USD, CNY, BRL }
public enum ProductStatus { Active, Inactive, OutOfStock }
public enum ListingType { Classico, Premium, Full }
public enum MatchStatus { Auto, Confirmed, Rejected, Review }
public enum MatchMethod { Embedding, EmbeddingLlm, Manual }
public enum OrderStatus { Created, Queued, Running, AwaitingHuman, PriceChanged, AddedToCart,
                          CheckoutApproved, AwaitingPayment, Completed, Failed, Cancelled }
public enum PurchaseStep { Queued, SessionAcquired, LoggedIn, ProductOpened, VariantSelected, QtySet,
                           AddedToCart, CartVerified, AwaitingApproval, CheckoutDone, Failed }
public enum EventStatus { Ok, Warn, Error }
public enum ProxyType { Residential, Datacenter }
public enum SessionStatus { Active, Expired, Banned }
public enum ScrapeJobType { SupplierCatalog, MarketplaceSearch, SmokeTest }
public enum ScrapeRunStatus { Pending, Running, Succeeded, Failed, Blocked }
public enum FxPair { USDBRL, CNYBRL }
public enum PriceEntityType { SupplierProduct, MarketplaceListing }
public enum AccountStatus { Active, Locked, NeedsLogin }
```

Persistência: `HasConversion<string>()` + `HasMaxLength` em todas as configurações. Valores em banco ficam PascalCase (`"Review"`), coerentes entre Web e Workers.

### 3. Entidades — código de referência

`Entities/Platform.cs`
```csharp
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

public sealed class Platform
{
    public short Id { get; set; }
    public PlatformCode Code { get; set; }
    public string BaseUrl { get; set; } = null!;
    public PlatformRole Role { get; set; }

    public ICollection<Seller> Sellers { get; set; } = [];
    public ICollection<SupplierProduct> SupplierProducts { get; set; } = [];
    public ICollection<MarketplaceListing> MarketplaceListings { get; set; } = [];
}
```

`Entities/SupplierProduct.cs`
```csharp
using System.Text.Json;
using ChinaMarket.Core.Enums;
using Pgvector;

namespace ChinaMarket.Core.Entities;

public sealed class SupplierProduct
{
    public long Id { get; set; }
    public short PlatformId { get; set; }
    public int? CategoryId { get; set; }
    public long? SellerId { get; set; }
    public string ExternalId { get; set; } = null!;
    public string Url { get; set; } = null!;
    public string TitleRaw { get; set; } = null!;
    public string TitleNormalized { get; set; } = null!;
    public Vector? TitleEmbedding { get; set; }
    public JsonDocument Attributes { get; set; } = JsonDocument.Parse("{}");
    public int Moq { get; set; } = 1;
    public decimal CurrentPriceOrig { get; set; }
    public Currency Currency { get; set; }
    public decimal? ShippingEstimateBrl { get; set; }
    public decimal? WeightKg { get; set; }
    public string? ImageUrl { get; set; }
    public ProductStatus Status { get; set; } = ProductStatus.Active;
    public DateTimeOffset? LastScrapedAt { get; set; }

    public Platform Platform { get; set; } = null!;
    public Category? Category { get; set; }
    public Seller? Seller { get; set; }
    public ICollection<ProductVariant> Variants { get; set; } = [];
    public ICollection<ProductMatch> Matches { get; set; } = [];
}
```

`Entities/PurchaseOrder.cs`
```csharp
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

public sealed class PurchaseOrder
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public long OpportunityId { get; set; }
    public short PlatformId { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.Created;
    public int RequestedQty { get; set; }
    public decimal EstTotalBrl { get; set; }
    public decimal FxRateLocked { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public uint RowVersion { get; set; }            // xmin — lock otimista (§4.1 "lock otimista")

    public AppUser User { get; set; } = null!;
    public Opportunity Opportunity { get; set; } = null!;
    public Platform Platform { get; set; } = null!;
    public ICollection<PurchaseOrderItem> Items { get; set; } = [];
    public ICollection<PurchaseEvent> Events { get; set; } = [];
}
```

`Entities/PriceHistory.cs` (hypertable — **sem PK surrogate**; chave composta `(entity_type, entity_id, captured_at)`)
```csharp
using ChinaMarket.Core.Enums;

namespace ChinaMarket.Core.Entities;

public sealed class PriceHistory
{
    public PriceEntityType EntityType { get; set; }
    public long EntityId { get; set; }
    public decimal Price { get; set; }
    public Currency Currency { get; set; }
    public decimal PriceBrl { get; set; }
    public decimal? FxRate { get; set; }
    public int? SoldCount { get; set; }
    public DateTimeOffset CapturedAt { get; set; } = DateTimeOffset.UtcNow;
}
```

`Entities/AppUser.cs` / `AppRole.cs` (Identity com PK `Guid`; detalhes em 00-05)
```csharp
using Microsoft.AspNetCore.Identity;

namespace ChinaMarket.Core.Entities;

public sealed class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = null!;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public ICollection<PurchaseOrder> Orders { get; set; } = [];
}

public sealed class AppRole : IdentityRole<Guid>;
```

Demais entidades (mesmo estilo, colunas conforme §2.1/§2.2):

| Entidade | Tabela | Observações |
|---|---|---|
| `Category` | `category` | `Name`, `Group: CategoryGroup`, `Keywords: string[]` (jsonb) |
| `Seller` | `seller` | unique `(PlatformId, ExternalId)`; `Rating numeric(3,2)`, `Score numeric(5,2)` |
| `ProductVariant` | `product_variant` | `Sku`, `Options: JsonDocument`, `PriceOrig`, `Stock`, `SelectorHint` |
| `MarketplaceListing` | `marketplace_listing` | igual a SupplierProduct sem MOQ/moeda; `CurrentPriceBrl`, `SoldCount`, `FreeShipping`, `ListingType?` |
| `ProductMatch` | `product_match` | unique `(SupplierProductId, MarketplaceListingId)`; `LlmRationale: JsonDocument?`; `ReviewedBy: Guid?` |
| `Opportunity` | `opportunity` | todas as colunas numeric(12,2) exceto `MarginPct numeric(6,2)`, scores numeric(5,2) |
| `PurchaseOrderItem` | `purchase_order_item` | FK para `ProductVariant` |
| `PurchaseEvent` | `purchase_event` | `Step: PurchaseStep`, `Status: EventStatus`, `Payload: JsonDocument?` |
| `PlatformAccount` | `platform_account` | `LoginEncrypted`, `SecretRef`, `Status: AccountStatus`, `LastLoginOk?` |
| `Proxy` | `proxy` | `Host`, `Port`, `Type: ProxyType`, `Country char(2)`, `HealthScore int = 100`, `BannedUntil?` |
| `BotSession` | `bot_session` | `StorageStateEncrypted: string?` (texto cifrado, não jsonb), `Fingerprint: JsonDocument`, `RequestsCount`, `ExpiresAt` |
| `ScrapeJob` | `scrape_job` | `JobType: ScrapeJobType`, `Cron`, `Params: JsonDocument`, `Enabled` |
| `ScrapeRun` | `scrape_run` | `Status: ScrapeRunStatus`, contadores, `Error: string?` |
| `FxRate` | `fx_rate` | `Pair: FxPair`, `Rate numeric(12,6)`, `Source`, `CapturedAt`; índice `(pair, captured_at desc)` |
| `TaxRule` | `tax_rule` | `Uf char(2)`, `ImportDutyPct`, `IcmsPct`, `DeMinimisUsd`, `ValidFrom`, `ValidTo?` |
| `FeeRule` | `fee_rule` | `PlatformId`, `ListingType?`, `CommissionPct`, `FixedFeeBrl`, `FixedFeeMaxPriceBrl?`, `ValidFrom`, `ValidTo?` |
| `MatchLabel` | `match_label` | `ProductMatchId`, `Label bool`, `LabeledBy Guid`, `Features JsonDocument`, `CreatedAt` |

### 4. `Data/AppDbContext.cs`

```csharp
using ChinaMarket.Core.Entities;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace ChinaMarket.Core.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser, AppRole, Guid>(options)
{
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
    public DbSet<ScrapeJob> ScrapeJobs => Set<ScrapeJob>();
    public DbSet<ScrapeRun> ScrapeRuns => Set<ScrapeRun>();
    public DbSet<FxRate> FxRates => Set<FxRate>();
    public DbSet<TaxRule> TaxRules => Set<TaxRule>();
    public DbSet<FeeRule> FeeRules => Set<FeeRule>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.HasPostgresExtension("vector");
        b.HasPostgresExtension("timescaledb");
        b.HasPostgresExtension("pgcrypto");
        b.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // Tabelas do Identity em snake_case e sem prefixo AspNet
        b.Entity<AppUser>().ToTable("app_user");
        b.Entity<AppRole>().ToTable("app_role");
        b.Entity<Microsoft.AspNetCore.Identity.IdentityUserRole<Guid>>().ToTable("app_user_role");
        b.Entity<Microsoft.AspNetCore.Identity.IdentityUserClaim<Guid>>().ToTable("app_user_claim");
        b.Entity<Microsoft.AspNetCore.Identity.IdentityUserLogin<Guid>>().ToTable("app_user_login");
        b.Entity<Microsoft.AspNetCore.Identity.IdentityUserToken<Guid>>().ToTable("app_user_token");
        b.Entity<Microsoft.AspNetCore.Identity.IdentityRoleClaim<Guid>>().ToTable("app_role_claim");
    }
}
```

Registro (Web e Workers), em `Data/DependencyInjection.cs`:
```csharp
public static IServiceCollection AddChinaMarketData(this IServiceCollection services, string connectionString) =>
    services.AddDbContextFactory<AppDbContext>(o => o
        .UseNpgsql(connectionString, npg => npg.UseVector().EnableRetryOnFailure(3))
        .UseSnakeCaseNamingConvention());
```

### 5. Configurações — exemplos

`Data/Configurations/SupplierProductConfiguration.cs`
```csharp
using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class SupplierProductConfiguration : IEntityTypeConfiguration<SupplierProduct>
{
    public void Configure(EntityTypeBuilder<SupplierProduct> e)
    {
        e.ToTable("supplier_product");
        e.HasKey(x => x.Id);
        e.Property(x => x.ExternalId).HasMaxLength(100).IsRequired();
        e.Property(x => x.Url).IsRequired();
        e.Property(x => x.TitleRaw).IsRequired();
        e.Property(x => x.TitleNormalized).IsRequired();
        e.Property(x => x.TitleEmbedding).HasColumnType("vector(1536)");
        e.Property(x => x.Attributes).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        e.Property(x => x.Moq).HasDefaultValue(1);
        e.Property(x => x.CurrentPriceOrig).HasPrecision(12, 4);
        e.Property(x => x.Currency).HasConversion<string>().HasMaxLength(3);
        e.Property(x => x.ShippingEstimateBrl).HasPrecision(12, 2);
        e.Property(x => x.WeightKg).HasPrecision(8, 3);
        e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        e.HasIndex(x => new { x.PlatformId, x.ExternalId }).IsUnique();
        e.HasIndex(x => x.TitleEmbedding)
            .HasDatabaseName("ix_supplier_product_embedding")
            .HasMethod("hnsw")
            .HasOperators("vector_cosine_ops");
        e.HasOne(x => x.Platform).WithMany(p => p.SupplierProducts).HasForeignKey(x => x.PlatformId);
        e.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
        e.HasOne(x => x.Seller).WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.SetNull);
    }
}
```

`Data/Configurations/PriceHistoryConfiguration.cs`
```csharp
public sealed class PriceHistoryConfiguration : IEntityTypeConfiguration<PriceHistory>
{
    public void Configure(EntityTypeBuilder<PriceHistory> e)
    {
        e.ToTable("price_history");
        e.HasKey(x => new { x.EntityType, x.EntityId, x.CapturedAt });   // Timescale exige a coluna de tempo na PK
        e.Property(x => x.EntityType).HasConversion<string>().HasMaxLength(20);
        e.Property(x => x.Price).HasPrecision(12, 4);
        e.Property(x => x.Currency).HasConversion<string>().HasMaxLength(3);
        e.Property(x => x.PriceBrl).HasPrecision(12, 2);
        e.Property(x => x.FxRate).HasPrecision(12, 6);
        e.Property(x => x.CapturedAt).HasDefaultValueSql("now()");
        e.HasIndex(x => new { x.EntityType, x.EntityId, x.CapturedAt }).IsDescending(false, false, true)
            .HasDatabaseName("ix_price_history_entity");
    }
}
```

`PurchaseOrderConfiguration`: `e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()")`; `e.Property(x => x.RowVersion).IsRowVersion()` (mapeia para `xmin` no Npgsql); `e.HasIndex(x => x.IdempotencyKey).IsUnique()`; `e.ToTable(t => t.HasCheckConstraint("ck_purchase_order_qty", "requested_qty > 0"))`.

`ProductMatchConfiguration`: `e.ToTable("product_match", t => t.HasCheckConstraint("ck_product_match_status", "status IN ('Auto','Confirmed','Rejected','Review')"))`.

### 6. Seed (`Data/Seed/`)

```csharp
public static class PlatformSeed
{
    public static readonly Platform[] Data =
    [
        new() { Id = 1, Code = PlatformCode.Rakumart,     BaseUrl = "https://www.rakumart.com.br",   Role = PlatformRole.Supplier },
        new() { Id = 2, Code = PlatformCode.AliExpress,   BaseUrl = "https://pt.aliexpress.com",     Role = PlatformRole.Supplier },
        new() { Id = 3, Code = PlatformCode.MercadoLivre, BaseUrl = "https://www.mercadolivre.com.br", Role = PlatformRole.Marketplace },
        new() { Id = 4, Code = PlatformCode.Shopee,       BaseUrl = "https://shopee.com.br",         Role = PlatformRole.Marketplace },
    ];
}

public static class CategorySeed
{
    public static readonly Category[] Data =
    [
        new() { Id = 1, Name = "Capinhas e películas",     Group = CategoryGroup.MobileAcc,      Keywords = ["capinha", "capa celular", "película", "screen protector", "phone case", "手机壳"] },
        new() { Id = 2, Name = "Carregadores e cabos",     Group = CategoryGroup.MobileAcc,      Keywords = ["carregador turbo", "cabo usb-c", "cabo lightning", "fast charger", "type-c cable"] },
        new() { Id = 3, Name = "Fones TWS",                Group = CategoryGroup.MobileAcc,      Keywords = ["fone bluetooth", "fone tws", "earbuds", "wireless earphone", "蓝牙耳机"] },
        new() { Id = 4, Name = "Power banks",              Group = CategoryGroup.MobileAcc,      Keywords = ["power bank", "bateria portátil", "carregador portátil", "10000mah", "20000mah"] },
        new() { Id = 5, Name = "Suportes e acessórios",    Group = CategoryGroup.MobileAcc,      Keywords = ["suporte celular", "anel magnético", "magsafe", "phone holder", "ring holder"] },
        new() { Id = 6, Name = "Smartwatches",             Group = CategoryGroup.HotElectronics, Keywords = ["smartwatch", "relógio inteligente", "smart watch", "智能手表"] },
        new() { Id = 7, Name = "Drones",                   Group = CategoryGroup.HotElectronics, Keywords = ["drone", "drone câmera", "e88 pro", "quadcopter", "无人机"] },
        new() { Id = 8, Name = "Caixas de som Bluetooth",  Group = CategoryGroup.HotElectronics, Keywords = ["caixa de som bluetooth", "bluetooth speaker", "mini speaker"] },
        new() { Id = 9, Name = "Mini projetores",          Group = CategoryGroup.HotElectronics, Keywords = ["mini projetor", "projetor portátil", "mini projector", "投影仪"] },
        new() { Id = 10, Name = "Gadgets automotivos",     Group = CategoryGroup.HotElectronics, Keywords = ["suporte veicular", "carregador veicular", "transmissor fm", "car charger"] },
    ];
}
```

Nas configurações: `e.HasData(PlatformSeed.Data)` / `e.HasData(CategorySeed.Data)`. `Keywords` mapeado com `HasColumnType("jsonb")` (Npgsql serializa `string[]` como JSON).

### 7. Design-time factory e migration

`Data/DesignTimeDbContextFactory.cs`
```csharp
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")
                 ?? "Host=localhost;Database=chinamarket;Username=chinamarket;Password=chinamarket";
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(cs, npg => npg.UseVector()).UseSnakeCaseNamingConvention().Options;
        return new AppDbContext(opts);
    }
}
```

```bash
dotnet tool install -g dotnet-ef --version 10.0.0
dotnet ef migrations add InitialSchema -p src/ChinaMarket.Core -s src/ChinaMarket.Web -o Migrations
```

Editar a migration gerada: **após** `CreateTable("price_history")` e **antes** dos índices, inserir:
```csharp
migrationBuilder.Sql("SELECT create_hypertable('price_history', 'captured_at', chunk_time_interval => INTERVAL '7 days');");
migrationBuilder.Sql("ALTER TABLE price_history SET (timescaledb.compress, timescaledb.compress_segmentby = 'entity_type, entity_id');");
migrationBuilder.Sql("SELECT add_compression_policy('price_history', INTERVAL '30 days');");
```
E no `Down`: `DROP TABLE price_history` já remove a hypertable. Validar com `dotnet ef migrations script --idempotent -o /tmp/check.sql` e revisar que `vector(1536)`, `USING hnsw` e `create_hypertable` aparecem no SQL.

### 8. Aplicação da migration no startup

Em `Data/MigrationExtensions.cs`:
```csharp
public static async Task MigrateDatabaseAsync(this IHost host, CancellationToken ct = default)
{
    using var scope = host.Services.CreateScope();
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
    await using var db = await factory.CreateDbContextAsync(ct);
    await db.Database.MigrateAsync(ct);
}
```
Chamado apenas pelo **Web** (`if (app.Environment.IsDevelopment() || cfg["Database:MigrateOnStartup"] == "true")`). Workers nunca migram.

## Critérios de aceite (Given/When/Then)

1. **Given** Postgres vazio (Testcontainers), **When** `db.Database.MigrateAsync()`, **Then** existem 22 tabelas de domínio + 7 do Identity, todas em snake_case, sem prefixo `AspNet`.
2. **Given** banco migrado, **When** `SELECT * FROM timescaledb_information.hypertables`, **Then** retorna `price_history`.
3. **Given** banco migrado, **When** `SELECT indexdef FROM pg_indexes WHERE indexname='ix_supplier_product_embedding'`, **Then** contém `USING hnsw` e `vector_cosine_ops`.
4. **Given** banco migrado, **When** `db.Platforms.CountAsync()` e `db.Categories.CountAsync()`, **Then** 4 e 10.
5. **Given** `ProductMatch` com `Status = MatchStatus.Review`, **When** salvo e lido via SQL cru, **Then** coluna `status` contém texto `'Review'`.
6. **Given** dois `PurchaseOrder` com a mesma `IdempotencyKey`, **When** `SaveChangesAsync`, **Then** lança `DbUpdateException` (unique).
7. **Given** `SupplierProduct` com `TitleEmbedding = new Vector(new float[1536])`, **When** salvo e consultado com `OrderBy(p => p.TitleEmbedding!.CosineDistance(q))`, **Then** query executa sem erro.
8. **Given** `dotnet ef migrations has-pending-model-changes`, **Then** retorna "No changes".

## Testes

`tests/ChinaMarket.UnitTests/Data/InitialSchemaTests.cs` (`[Collection(nameof(PostgresCollection))]`, `[Trait("Category","Data")]`):

```csharp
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
}
```

Outros testes: `EnumsPersistedAsStringTests`, `IdempotencyKeyUniqueTests`, `VectorRoundTripTests`, `ModelSnapshotUpToDateTests` (compara `db.GetService<IMigrationsModelDiffer>().HasDifferences(...)` = false).

## Definition of Done (checklist)

- [ ] 22 entidades em `Entities/`, 18 enums em `Enums/`, 22 `IEntityTypeConfiguration` em `Data/Configurations/`
- [ ] `AppDbContext : IdentityDbContext<AppUser, AppRole, Guid>` com 3 extensões Postgres e tabelas Identity renomeadas
- [ ] `AddChinaMarketData` (factory) e `MigrateDatabaseAsync` no Core
- [ ] Migration `InitialSchema` com `create_hypertable`, compressão e índices HNSW; `Down` reversível
- [ ] Seed de 4 plataformas e 10 categorias (5 Grupo 1, 5 Grupo 2) via `HasData`
- [ ] `dotnet ef migrations script --idempotent` gera SQL sem erro e contém `vector(1536)`, `USING hnsw`, `create_hypertable`
- [ ] Testes `Category=Data` verdes com Testcontainers
- [ ] Nenhum DataAnnotation nas entidades; `dotnet build -warnaserror` verde

## Riscos e observações

- **`HasData` com `JsonDocument`/arrays**: o EF compara valores de seed no snapshot; `string[]` funciona, `JsonDocument` não (não usar em seed). `Category.Keywords` é `string[]`, por isso seguro.
- **Hypertable e PK**: Timescale exige que toda unique/PK inclua `captured_at`; por isso `PriceHistory` não tem `Id bigserial` (difere levemente do ER §2.1, mantendo o DDL §2.2).
- **`xmin` como rowversion**: funciona apenas no Npgsql; testes com SQLite in-memory não cobrem concorrência — usar Testcontainers.
- **Enum como string + CHECK**: ao adicionar valor em enum, criar migration que altera o `CHECK`. Documentar no `Enums/README` interno (comentário XML na enum).
- **Tamanho do vetor fixo em 1536** (`text-embedding-3-small`). Trocar para `bge-m3` (1024) exige migration; manter `EmbeddingOptions.Dimensions` na fase 03 apontando para o mesmo valor.

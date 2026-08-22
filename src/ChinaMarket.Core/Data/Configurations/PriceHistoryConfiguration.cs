using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class PriceHistoryConfiguration : IEntityTypeConfiguration<PriceHistory>
{
    public void Configure(EntityTypeBuilder<PriceHistory> builder)
    {
        builder.ToTable("price_history");
        builder.HasKey(x => new { x.EntityType, x.EntityId, x.CapturedAt });   // Timescale exige a coluna de tempo na PK
        builder.Property(x => x.EntityType).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.Price).HasPrecision(12, 4);
        builder.Property(x => x.Currency).HasConversion<string>().HasMaxLength(3);
        builder.Property(x => x.PriceBrl).HasPrecision(12, 2);
        builder.Property(x => x.FxRate).HasPrecision(12, 6);
        builder.Property(x => x.CapturedAt).HasDefaultValueSql("now()");
        builder.HasIndex(x => new { x.EntityType, x.EntityId, x.CapturedAt }).IsDescending(false, false, true)
            .HasDatabaseName("ix_price_history_entity");
    }
}

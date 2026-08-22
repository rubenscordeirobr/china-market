using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class FxRateConfiguration : IEntityTypeConfiguration<FxRate>
{
    public void Configure(EntityTypeBuilder<FxRate> builder)
    {
        builder.ToTable("fx_rate");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Pair).HasConversion<string>().HasMaxLength(6).IsRequired();
        builder.Property(x => x.Rate).HasPrecision(12, 6);
        builder.Property(x => x.Source).HasMaxLength(50).IsRequired();
        builder.Property(x => x.CapturedAt).HasDefaultValueSql("now()");
        builder.HasIndex(x => new { x.Pair, x.CapturedAt }).IsDescending(false, true)
            .HasDatabaseName("ix_fx_rate_pair_captured_at");
    }
}

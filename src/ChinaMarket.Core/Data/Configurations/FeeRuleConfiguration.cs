using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class FeeRuleConfiguration : IEntityTypeConfiguration<FeeRule>
{
    public void Configure(EntityTypeBuilder<FeeRule> builder)
    {
        builder.ToTable("fee_rule");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ListingType).HasConversion<string>().HasMaxLength(20);
        builder.Property(x => x.CommissionPct).HasPrecision(5, 2);
        builder.Property(x => x.FixedFeeBrl).HasPrecision(12, 2);
        builder.Property(x => x.FixedFeeMaxPriceBrl).HasPrecision(12, 2);
        builder.HasIndex(x => new { x.PlatformId, x.ValidFrom });
        builder.HasOne(x => x.Platform).WithMany().HasForeignKey(x => x.PlatformId);
    }
}

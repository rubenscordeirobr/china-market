using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class OpportunityConfiguration : IEntityTypeConfiguration<Opportunity>
{
    public void Configure(EntityTypeBuilder<Opportunity> builder)
    {
        builder.ToTable("opportunity");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.CostUnitBrl).HasPrecision(12, 2);
        builder.Property(x => x.LandedCostBrl).HasPrecision(12, 2);
        builder.Property(x => x.SellPriceBrl).HasPrecision(12, 2);
        builder.Property(x => x.MarketplaceFeeBrl).HasPrecision(12, 2);
        builder.Property(x => x.NetMarginBrl).HasPrecision(12, 2);
        builder.Property(x => x.MarginPct).HasPrecision(6, 2);
        builder.Property(x => x.DemandScore).HasPrecision(5, 2);
        builder.Property(x => x.OpportunityScore).HasPrecision(5, 2);
        builder.Property(x => x.ComputedAt).HasDefaultValueSql("now()");
        builder.HasOne(x => x.Match).WithMany().HasForeignKey(x => x.ProductMatchId);
    }
}

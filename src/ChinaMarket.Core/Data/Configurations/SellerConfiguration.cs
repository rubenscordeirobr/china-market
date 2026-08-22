using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class SellerConfiguration : IEntityTypeConfiguration<Seller>
{
    public void Configure(EntityTypeBuilder<Seller> builder)
    {
        builder.ToTable("seller");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalId).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Rating).HasPrecision(3, 2);
        builder.Property(x => x.ReviewsCount).HasDefaultValue(0);
        builder.Property(x => x.SalesCount).HasDefaultValue(0);
        builder.Property(x => x.Score).HasPrecision(5, 2);
        builder.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        builder.HasIndex(x => new { x.PlatformId, x.ExternalId }).IsUnique();
        builder.HasOne(x => x.Platform).WithMany(p => p.Sellers).HasForeignKey(x => x.PlatformId);
    }
}

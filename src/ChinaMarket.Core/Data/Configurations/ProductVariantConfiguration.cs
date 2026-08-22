using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class ProductVariantConfiguration : IEntityTypeConfiguration<ProductVariant>
{
    public void Configure(EntityTypeBuilder<ProductVariant> builder)
    {
        builder.ToTable("product_variant");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Sku).HasMaxLength(100);
        builder.Property(x => x.Options).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.Property(x => x.PriceOrig).HasPrecision(12, 4);
        builder.HasOne(x => x.SupplierProduct).WithMany(p => p.Variants).HasForeignKey(x => x.SupplierProductId);
    }
}

using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class SupplierProductConfiguration : IEntityTypeConfiguration<SupplierProduct>
{
    public void Configure(EntityTypeBuilder<SupplierProduct> builder)
    {
        builder.ToTable("supplier_product");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalId).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Url).IsRequired();
        builder.Property(x => x.TitleRaw).IsRequired();
        builder.Property(x => x.TitleNormalized).IsRequired();
        builder.Property(x => x.TitleEmbedding).HasColumnType("vector(1536)");
        builder.Property(x => x.Attributes).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.Property(x => x.Moq).HasDefaultValue(1);
        builder.Property(x => x.CurrentPriceOrig).HasPrecision(12, 4);
        builder.Property(x => x.Currency).HasConversion<string>().HasMaxLength(3);
        builder.Property(x => x.ShippingEstimateBrl).HasPrecision(12, 2);
        builder.Property(x => x.WeightKg).HasPrecision(8, 3);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(x => new { x.PlatformId, x.ExternalId }).IsUnique();
        builder.HasIndex(x => x.TitleEmbedding)
            .HasDatabaseName("ix_supplier_product_embedding")
            .HasMethod("hnsw")
            .HasOperators("vector_cosine_ops");
        builder.HasOne(x => x.Platform).WithMany(p => p.SupplierProducts).HasForeignKey(x => x.PlatformId);
        builder.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
        builder.HasOne(x => x.Seller).WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.SetNull);
    }
}

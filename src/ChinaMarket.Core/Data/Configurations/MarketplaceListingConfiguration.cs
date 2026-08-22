using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class MarketplaceListingConfiguration : IEntityTypeConfiguration<MarketplaceListing>
{
    public void Configure(EntityTypeBuilder<MarketplaceListing> builder)
    {
        builder.ToTable("marketplace_listing");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ExternalId).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Url).IsRequired();
        builder.Property(x => x.TitleRaw).IsRequired();
        builder.Property(x => x.TitleNormalized).IsRequired();
        builder.Property(x => x.TitleEmbedding).HasColumnType("vector(1536)");
        builder.Property(x => x.Attributes).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.Property(x => x.CurrentPriceBrl).HasPrecision(12, 2);
        builder.Property(x => x.Rating).HasPrecision(3, 2);
        builder.Property(x => x.FreeShipping).HasDefaultValue(false);
        builder.Property(x => x.ListingType).HasConversion<string>().HasMaxLength(20);
        builder.HasIndex(x => new { x.PlatformId, x.ExternalId }).IsUnique();
        builder.HasIndex(x => x.TitleEmbedding)
            .HasDatabaseName("ix_listing_embedding")
            .HasMethod("hnsw")
            .HasOperators("vector_cosine_ops");
        builder.HasOne(x => x.Platform).WithMany(p => p.MarketplaceListings).HasForeignKey(x => x.PlatformId);
        builder.HasOne(x => x.Seller).WithMany().HasForeignKey(x => x.SellerId).OnDelete(DeleteBehavior.SetNull);
    }
}

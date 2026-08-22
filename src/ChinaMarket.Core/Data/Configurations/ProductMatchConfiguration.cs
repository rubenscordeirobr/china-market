using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class ProductMatchConfiguration : IEntityTypeConfiguration<ProductMatch>
{
    public void Configure(EntityTypeBuilder<ProductMatch> builder)
    {
        // Ao acrescentar valor em MatchStatus, criar migration que altera este CHECK.
        builder.ToTable("product_match", t => t.HasCheckConstraint("ck_product_match_status",
            "status IN ('Auto','Confirmed','Rejected','Review')"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.SimilarityScore).HasPrecision(5, 4);
        builder.Property(x => x.LlmConfidence).HasPrecision(5, 4);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(12).IsRequired();
        builder.Property(x => x.Method).HasConversion<string>().HasMaxLength(30);
        builder.Property(x => x.LlmRationale).HasColumnType("jsonb");
        builder.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        builder.HasIndex(x => new { x.SupplierProductId, x.MarketplaceListingId }).IsUnique();
        builder.HasOne(x => x.SupplierProduct).WithMany(p => p.Matches).HasForeignKey(x => x.SupplierProductId);
        builder.HasOne(x => x.MarketplaceListing).WithMany(l => l.Matches).HasForeignKey(x => x.MarketplaceListingId);
    }
}

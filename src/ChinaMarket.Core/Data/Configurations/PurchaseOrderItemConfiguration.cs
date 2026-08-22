using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class PurchaseOrderItemConfiguration : IEntityTypeConfiguration<PurchaseOrderItem>
{
    public void Configure(EntityTypeBuilder<PurchaseOrderItem> builder)
    {
        builder.ToTable("purchase_order_item");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.UnitPriceOrig).HasPrecision(12, 4);
        builder.Property(x => x.UnitPriceBrl).HasPrecision(12, 2);
        builder.HasOne(x => x.Order).WithMany(o => o.Items).HasForeignKey(x => x.PurchaseOrderId);
        // Restrict: apagar uma variação de produto não pode apagar o histórico de compras.
        builder.HasOne(x => x.Variant).WithMany().HasForeignKey(x => x.ProductVariantId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

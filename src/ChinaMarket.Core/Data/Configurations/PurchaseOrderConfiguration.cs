using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class PurchaseOrderConfiguration : IEntityTypeConfiguration<PurchaseOrder>
{
    public void Configure(EntityTypeBuilder<PurchaseOrder> builder)
    {
        builder.ToTable("purchase_order", t => t.HasCheckConstraint("ck_purchase_order_qty", "requested_qty > 0"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(x => x.EstTotalBrl).HasPrecision(12, 2);
        builder.Property(x => x.FxRateLocked).HasPrecision(12, 6);
        builder.Property(x => x.IdempotencyKey).HasMaxLength(64).IsRequired();
        builder.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        builder.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
        builder.Property(x => x.RowVersion).IsRowVersion();     // xmin — lock otimista do Npgsql
        builder.HasIndex(x => x.IdempotencyKey).IsUnique();
        // Restrict: pedidos são registro de negócio e não podem ser apagados em cascata.
        builder.HasOne(x => x.User).WithMany(u => u.Orders).HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.Opportunity).WithMany().HasForeignKey(x => x.OpportunityId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.Platform).WithMany().HasForeignKey(x => x.PlatformId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

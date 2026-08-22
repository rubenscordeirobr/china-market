using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class PurchaseEventConfiguration : IEntityTypeConfiguration<PurchaseEvent>
{
    public void Configure(EntityTypeBuilder<PurchaseEvent> builder)
    {
        builder.ToTable("purchase_event");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Step).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(12).IsRequired();
        builder.Property(x => x.Payload).HasColumnType("jsonb");
        builder.Property(x => x.OccurredAt).HasDefaultValueSql("now()");
        builder.HasIndex(x => new { x.PurchaseOrderId, x.OccurredAt });
        builder.HasOne(x => x.Order).WithMany(o => o.Events).HasForeignKey(x => x.PurchaseOrderId);
    }
}

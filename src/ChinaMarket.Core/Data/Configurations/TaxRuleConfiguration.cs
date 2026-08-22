using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class TaxRuleConfiguration : IEntityTypeConfiguration<TaxRule>
{
    public void Configure(EntityTypeBuilder<TaxRule> builder)
    {
        builder.ToTable("tax_rule");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Uf).HasMaxLength(2).IsFixedLength().IsRequired();
        builder.Property(x => x.ImportDutyPct).HasPrecision(5, 2);
        builder.Property(x => x.IcmsPct).HasPrecision(5, 2);
        builder.Property(x => x.DeMinimisUsd).HasPrecision(12, 2);
        builder.HasIndex(x => new { x.Uf, x.ValidFrom });
    }
}

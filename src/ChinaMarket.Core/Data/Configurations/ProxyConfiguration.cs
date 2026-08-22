using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class ProxyConfiguration : IEntityTypeConfiguration<Proxy>
{
    public void Configure(EntityTypeBuilder<Proxy> builder)
    {
        builder.ToTable("proxy");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Host).HasMaxLength(255).IsRequired();
        builder.Property(x => x.Type).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.Country).HasMaxLength(2).IsFixedLength().IsRequired();
        builder.Property(x => x.Username).HasMaxLength(255);
        builder.HasIndex(x => new { x.Host, x.Port }).IsUnique();
    }
}

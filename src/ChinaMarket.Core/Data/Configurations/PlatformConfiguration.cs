using ChinaMarket.Core.Data.Seed;
using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class PlatformConfiguration : IEntityTypeConfiguration<Platform>
{
    public void Configure(EntityTypeBuilder<Platform> builder)
    {
        builder.ToTable("platform");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.BaseUrl).IsRequired();
        builder.Property(x => x.Role).HasConversion<string>().HasMaxLength(12).IsRequired();
        builder.HasIndex(x => x.Code).IsUnique();
        builder.HasData(PlatformSeed.Data);
    }
}

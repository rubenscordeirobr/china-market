using ChinaMarket.Core.Data.Seed;
using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class CategoryConfiguration : IEntityTypeConfiguration<Category>
{
    public void Configure(EntityTypeBuilder<Category> builder)
    {
        builder.ToTable("category");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Name).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Group).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.Keywords).HasColumnType("jsonb").IsRequired();
        builder.HasData(CategorySeed.Data);
    }
}

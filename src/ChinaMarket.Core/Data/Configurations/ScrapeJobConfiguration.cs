using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class ScrapeJobConfiguration : IEntityTypeConfiguration<ScrapeJob>
{
    public void Configure(EntityTypeBuilder<ScrapeJob> builder)
    {
        builder.ToTable("scrape_job");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.JobType).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(x => x.Cron).HasMaxLength(50).IsRequired();
        builder.Property(x => x.Params).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.HasOne(x => x.Platform).WithMany().HasForeignKey(x => x.PlatformId);
        builder.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
    }
}

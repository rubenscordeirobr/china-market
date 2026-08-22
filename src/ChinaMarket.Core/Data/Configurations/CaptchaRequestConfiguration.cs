using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class CaptchaRequestConfiguration : IEntityTypeConfiguration<CaptchaRequest>
{
    public void Configure(EntityTypeBuilder<CaptchaRequest> builder)
    {
        builder.ToTable("captcha_request");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
        builder.Property(x => x.Platform).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(30).IsRequired();
        builder.Property(x => x.PageUrl).HasMaxLength(2000).IsRequired();
        builder.Property(x => x.ScreenshotPath).HasMaxLength(500);
        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        // A UI da fila humana lista os pendentes mais antigos primeiro
        builder.HasIndex(x => new { x.Status, x.CreatedAt });
    }
}

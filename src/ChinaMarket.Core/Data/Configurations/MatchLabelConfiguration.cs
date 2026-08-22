using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class MatchLabelConfiguration : IEntityTypeConfiguration<MatchLabel>
{
    public void Configure(EntityTypeBuilder<MatchLabel> builder)
    {
        builder.ToTable("match_label");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Features).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
        builder.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        // Restrict: rótulos são dados de treino (§3.2) e não podem sumir junto com o match.
        builder.HasOne(x => x.ProductMatch).WithMany(m => m.Labels).HasForeignKey(x => x.ProductMatchId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

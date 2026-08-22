using ChinaMarket.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ChinaMarket.Core.Data.Configurations;

public sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> builder)
    {
        // O nome da tabela (app_user) e as demais colunas do Identity são definidos no AppDbContext.
        builder.Property(x => x.DisplayName).HasMaxLength(100).IsRequired();
    }
}

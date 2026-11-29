using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lantern.Data.Configurations;

public sealed class TransferFileConfiguration : IEntityTypeConfiguration<TransferFileEntity>
{
    public void Configure(EntityTypeBuilder<TransferFileEntity> builder)
    {
        builder.ToTable("TransferFiles");
        builder.HasKey(file => file.Id);
        builder.Property(file => file.FileName).IsRequired().HasMaxLength(512);
        builder.Property(file => file.FileHash).HasMaxLength(64);
        builder.Property(file => file.LocalPath).HasMaxLength(1024);

        builder.HasIndex(file => file.TransferId);
        // Filename search scans this column on every history search.
        builder.HasIndex(file => file.FileName);
    }
}

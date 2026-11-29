using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lantern.Data.Configurations;

public sealed class TransferEventConfiguration : IEntityTypeConfiguration<TransferEventEntity>
{
    public void Configure(EntityTypeBuilder<TransferEventEntity> builder)
    {
        builder.ToTable("TransferEvents");
        builder.HasKey(entry => entry.Id);
        builder.Property(entry => entry.Description).HasMaxLength(1024);

        builder.HasIndex(entry => entry.TransferId);
        builder.HasIndex(entry => entry.OccurredAtUtc);
    }
}

using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lantern.Data.Configurations;

public sealed class TransferConfiguration : IEntityTypeConfiguration<TransferEntity>
{
    public void Configure(EntityTypeBuilder<TransferEntity> builder)
    {
        builder.ToTable("Transfers");
        builder.HasKey(transfer => transfer.Id);
        builder.Property(transfer => transfer.Id).ValueGeneratedNever();
        builder.Property(transfer => transfer.RemoteDeviceName).IsRequired().HasMaxLength(128);
        builder.Property(transfer => transfer.RemoteDeviceIp).HasMaxLength(45);
        builder.Property(transfer => transfer.ErrorMessage).HasMaxLength(1024);
        builder.Property(transfer => transfer.DestinationDirectory).HasMaxLength(1024);

        builder.HasIndex(transfer => transfer.CreatedAtUtc);
        builder.HasIndex(transfer => transfer.Status);
        builder.HasIndex(transfer => transfer.Direction);
        builder.HasIndex(transfer => transfer.RemoteDeviceId);
        builder.HasIndex(transfer => transfer.RetryOfTransferId);

        builder
            .HasMany(transfer => transfer.Files)
            .WithOne(file => file.Transfer)
            .HasForeignKey(file => file.TransferId)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);

        builder
            .HasMany(transfer => transfer.Events)
            .WithOne(entry => entry.Transfer)
            .HasForeignKey(entry => entry.TransferId)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);

        // Self-reference for retry linkage; broken links do not destroy history.
        builder
            .HasOne<TransferEntity>()
            .WithMany()
            .HasForeignKey(transfer => transfer.RetryOfTransferId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

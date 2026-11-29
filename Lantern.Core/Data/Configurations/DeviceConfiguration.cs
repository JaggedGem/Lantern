using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lantern.Data.Configurations;

public sealed class DeviceConfiguration : IEntityTypeConfiguration<DeviceEntity>
{
    public void Configure(EntityTypeBuilder<DeviceEntity> builder)
    {
        builder.ToTable("Devices");
        builder.HasKey(device => device.Id);
        builder.Property(device => device.Id).ValueGeneratedNever();
        builder.Property(device => device.AdvertisedName).IsRequired().HasMaxLength(128);
        builder.Property(device => device.CustomName).HasMaxLength(128);
        builder.Property(device => device.LastKnownIpAddress).IsRequired().HasMaxLength(45);
        builder.Property(device => device.LastKnownPort).IsRequired();

        builder.HasIndex(device => device.IsFavorite);
        builder.HasIndex(device => device.LastSeenAtUtc);
        builder.HasIndex(device => device.AdvertisedName);

        // Forgetting a device must not destroy its transfer history.
        builder
            .HasMany(device => device.Transfers)
            .WithOne(transfer => transfer.RemoteDevice)
            .HasForeignKey(transfer => transfer.RemoteDeviceId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

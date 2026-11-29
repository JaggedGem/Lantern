using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data;

public sealed class LanternDbContext(DbContextOptions<LanternDbContext> options) : DbContext(options)
{
    public DbSet<DeviceEntity> Devices => Set<DeviceEntity>();
    public DbSet<TransferEntity> Transfers => Set<TransferEntity>();
    public DbSet<TransferFileEntity> TransferFiles => Set<TransferFileEntity>();
    public DbSet<TransferEventEntity> TransferEvents => Set<TransferEventEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(LanternDbContext).Assembly);
    }
}

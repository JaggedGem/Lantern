using System.IO;
using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data.Services;

/// <summary>Database operations for the persistent device registry.</summary>
/// <remarks>
/// Presence (online/offline) is intentionally not stored here; it comes from live discovery.
/// This registry keeps devices known while they are away from the network.
/// </remarks>
public sealed class DeviceRegistry(IDbContextFactory<LanternDbContext> factory)
{
    /// <summary>Insert or update a device from a discovery/endpoint observation.</summary>
    /// <returns>True when a new record was created.</returns>
    public async Task<bool> UpsertObservationAsync(
        Guid id,
        string advertisedName,
        string ipAddress,
        int port,
        DateTime observedAtUtc,
        bool manuallyAdded = false,
        CancellationToken token = default
    )
    {
        if (id == Guid.Empty) throw new ArgumentException("Empty device identifier.", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(advertisedName);
        ArgumentException.ThrowIfNullOrWhiteSpace(ipAddress);
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var device = await context.Devices.FindAsync([id], token).ConfigureAwait(false);
        var created = device is null;
        var changed = created;
        if (device is null)
        {
            device = new DeviceEntity
            {
                Id = id,
                AdvertisedName = advertisedName,
                LastKnownIpAddress = ipAddress,
                LastKnownPort = port,
                FirstSeenAtUtc = observedAtUtc,
                LastSeenAtUtc = observedAtUtc,
                CreatedAtUtc = observedAtUtc,
                UpdatedAtUtc = observedAtUtc,
                IsManuallyAdded = manuallyAdded,
            };
            context.Devices.Add(device);
        }
        else
        {
            if (device.AdvertisedName != advertisedName)
            {
                device.AdvertisedName = advertisedName;
                changed = true;
            }
            if (device.LastKnownIpAddress != ipAddress || device.LastKnownPort != port)
            {
                device.LastKnownIpAddress = ipAddress;
                device.LastKnownPort = port;
                changed = true;
            }
            // Only manual entries can be demoted to manual=false; discovery never flips it.
            if (manuallyAdded && !device.IsManuallyAdded)
            {
                device.IsManuallyAdded = true;
                changed = true;
            }
        }
        if (changed || observedAtUtc > device.LastSeenAtUtc)
        {
            if (observedAtUtc > device.LastSeenAtUtc) device.LastSeenAtUtc = observedAtUtc;
            device.UpdatedAtUtc = DateTime.UtcNow;
            await context.SaveChangesAsync(token).ConfigureAwait(false);
        }
        return created;
    }

    /// <summary>Saved devices with optional search (display name or address) and favorites filter.</summary>
    public async Task<IReadOnlyList<DeviceEntity>> SearchAsync(
        string? search = null,
        bool favoritesOnly = false,
        DeviceSort sort = DeviceSort.LastSeenNewest,
        CancellationToken token = default
    )
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var query = context.Devices.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = search.Trim();
            query = query.Where(device =>
                (device.CustomName ?? device.AdvertisedName).Contains(pattern)
                || device.AdvertisedName.Contains(pattern)
                || device.LastKnownIpAddress.Contains(pattern)
            );
        }
        if (favoritesOnly) query = query.Where(device => device.IsFavorite);
        query = sort switch
        {
            DeviceSort.Name => query.OrderBy(device => device.CustomName ?? device.AdvertisedName),
            DeviceSort.LastSeenNewest => query.OrderByDescending(device => device.LastSeenAtUtc),
            DeviceSort.OldestFirst => query.OrderBy(device => device.LastSeenAtUtc),
            _ => query.OrderByDescending(device => device.IsFavorite)
                .ThenByDescending(device => device.LastSeenAtUtc),
        };
        return await query.Take(MaximumResults).ToListAsync(token).ConfigureAwait(false);
    }

    public const int MaximumResults = 5000;

    public async Task<DeviceEntity?> FindAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await context.Devices.AsNoTracking().FirstOrDefaultAsync(device => device.Id == id, token).ConfigureAwait(false);
    }

    public async Task<bool> SetFavoriteAsync(Guid id, bool favorite, CancellationToken token = default)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await UpdateDeviceAsync(context, id, token, device => device.IsFavorite = favorite).ConfigureAwait(false);
    }

    /// <summary>Sets or clears the user-defined display name. Null or blank clears it.</summary>
    public async Task<bool> SetCustomNameAsync(Guid id, string? customName, CancellationToken token = default)
    {
        customName = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();
        if (customName is { Length: > 128 }) throw new ArgumentException("The custom name is too long.", nameof(customName));
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await UpdateDeviceAsync(context, id, token, device => device.CustomName = customName).ConfigureAwait(false);
    }

    /// <summary>Deletes the saved-device entry. Historical transfers are preserved (FK set-null).</summary>
    public async Task<bool> ForgetAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var rows = await context.Devices.Where(device => device.Id == id).ExecuteDeleteAsync(token).ConfigureAwait(false);
        return rows > 0;
    }

    /// <summary>Aggregated per-device statistics for the details view.</summary>
    public async Task<DeviceStatistics?> GetStatisticsAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var query = context.Transfers.AsNoTracking().Where(transfer => transfer.RemoteDeviceId == id);
        var completed = query.Where(transfer => transfer.Status == TransferRecordStatus.Completed);
        return new DeviceStatistics(
            await query.CountAsync(token).ConfigureAwait(false),
            await completed.CountAsync(token).ConfigureAwait(false),
            await completed.Where(transfer => transfer.Direction == TransferRecordDirection.Outgoing)
                .SumAsync(transfer => (long?)transfer.TotalBytes, token).ConfigureAwait(false) ?? 0,
            await completed.Where(transfer => transfer.Direction == TransferRecordDirection.Incoming)
                .SumAsync(transfer => (long?)transfer.TotalBytes, token).ConfigureAwait(false) ?? 0,
            await completed.MaxAsync(transfer => (DateTime?)transfer.CompletedAtUtc, token).ConfigureAwait(false)
        );
    }

    private static async Task<bool> UpdateDeviceAsync(
        LanternDbContext context,
        Guid id,
        CancellationToken token,
        Action<DeviceEntity> change
    )
    {
        var device = await context.Devices.FirstOrDefaultAsync(candidate => candidate.Id == id, token).ConfigureAwait(false);
        if (device is null) return false;
        change(device);
        device.UpdatedAtUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(token).ConfigureAwait(false);
        return true;
    }
}

public enum DeviceSort
{
    FavoritesFirst,
    Name,
    LastSeenNewest,
    OldestFirst,
}

public sealed record DeviceStatistics(
    int TotalTransfers,
    int CompletedTransfers,
    long BytesSent,
    long BytesReceived,
    DateTime? LastSuccessfulTransferAtUtc
);

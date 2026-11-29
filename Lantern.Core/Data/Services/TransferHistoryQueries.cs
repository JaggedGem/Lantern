using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data.Services;

public sealed record TransferHistoryPage(IReadOnlyList<TransferEntity> Items, int TotalCount);

/// <summary>Source files and metadata needed to retry a failed outgoing transfer.</summary>
public sealed record RetrySource(
    Guid TransferId,
    Guid RemoteDeviceId,
    string RemoteDeviceName,
    IReadOnlyList<RetrySourceFile> Files
);

public sealed record RetrySourceFile(long FileId, string FileName, long FileSize, string LocalPath);

public sealed partial class TransferHistoryService
{
    /// <summary>Paged, filtered history search executed entirely in SQL.</summary>
    public async Task<TransferHistoryPage> SearchAsync(TransferHistoryFilter filter, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var take = Math.Clamp(filter.Take, 1, TransferHistoryFilter.MaximumPageSize);
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var query = context.Transfers.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var pattern = filter.Search.Trim();
            query = query.Where(transfer =>
                transfer.RemoteDeviceName.Contains(pattern)
                || (transfer.RemoteDeviceIp != null && transfer.RemoteDeviceIp.Contains(pattern))
                || transfer.Files.Any(file => file.FileName.Contains(pattern))
            );
        }
        if (filter.Direction.HasValue) query = query.Where(transfer => transfer.Direction == filter.Direction.Value);
        if (filter.Status.HasValue) query = query.Where(transfer => transfer.Status == filter.Status.Value);
        if (filter.RemoteDeviceId.HasValue) query = query.Where(transfer => transfer.RemoteDeviceId == filter.RemoteDeviceId.Value);
        if (filter.FromUtc.HasValue) query = query.Where(transfer => transfer.CreatedAtUtc >= filter.FromUtc.Value);
        if (filter.ToUtc.HasValue) query = query.Where(transfer => transfer.CreatedAtUtc < filter.ToUtc.Value);
        var total = await query.CountAsync(token).ConfigureAwait(false);
        query = filter.Sort switch
        {
            TransferHistorySort.OldestFirst => query.OrderBy(transfer => transfer.CreatedAtUtc),
            TransferHistorySort.LargestFirst => query.OrderByDescending(transfer => transfer.TotalBytes),
            TransferHistorySort.SmallestFirst => query.OrderBy(transfer => transfer.TotalBytes),
            TransferHistorySort.DeviceName => query.OrderBy(transfer => transfer.RemoteDeviceName)
                .ThenByDescending(transfer => transfer.CreatedAtUtc),
            TransferHistorySort.Status => query.OrderBy(transfer => transfer.Status)
                .ThenByDescending(transfer => transfer.CreatedAtUtc),
            _ => query.OrderByDescending(transfer => transfer.CreatedAtUtc),
        };
        var items = await query
            .Skip(Math.Max(0, filter.Skip))
            .Take(take)
            .Include(transfer => transfer.Files)
            .ToListAsync(token)
            .ConfigureAwait(false);
        return new TransferHistoryPage(items, total);
    }

    /// <summary>One transfer with its files and event timeline.</summary>
    public async Task<TransferEntity?> GetDetailsAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await context
            .Transfers
            .AsNoTracking()
            .Include(transfer => transfer.Files)
            .Include(transfer => transfer.Events)
            .FirstOrDefaultAsync(transfer => transfer.Id == id, token)
            .ConfigureAwait(false);
    }

    /// <summary>Deletes one history record and its child rows (cascade). Never touches real files.</summary>
    public async Task<bool> DeleteAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var rows = await context.Transfers.Where(transfer => transfer.Id == id).ExecuteDeleteAsync(token).ConfigureAwait(false);
        return rows > 0;
    }

    /// <summary>Clears all history records; physical files are never touched.</summary>
    public async Task<int> ClearAsync(CancellationToken token = default)
    {
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await context.Transfers.ExecuteDeleteAsync(token).ConfigureAwait(false);
    }

    /// <summary>Loads a failed outgoing transfer's original source files for a retry.</summary>
    public async Task<RetrySource?> GetRetrySourceAsync(Guid id, CancellationToken token = default)
    {
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfer = await context
            .Transfers
            .AsNoTracking()
            .Include(candidate => candidate.Files)
            .FirstOrDefaultAsync(candidate => candidate.Id == id, token)
            .ConfigureAwait(false);
        if (transfer is null
            || transfer.Direction != TransferRecordDirection.Outgoing
            || transfer.Status is not (TransferRecordStatus.Failed or TransferRecordStatus.Cancelled))
            return null;
        var files = transfer
            .Files
            .Where(file => !string.IsNullOrEmpty(file.LocalPath))
            .Select(file => new RetrySourceFile(file.Id, file.FileName, file.FileSize, file.LocalPath!))
            .ToArray();
        return new RetrySource(transfer.Id, transfer.RemoteDeviceId ?? Guid.Empty, transfer.RemoteDeviceName, files);
    }
}

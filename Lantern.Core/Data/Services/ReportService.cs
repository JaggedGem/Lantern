using System.Globalization;
using System.Text;
using System.Text.Json;
using Lantern.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data.Services;

/// <summary>Statistics over persisted transfers. Empty datasets yield zeroed summaries, never exceptions.</summary>
public sealed record TransferSummary(
    int TotalTransfers,
    int CompletedTransfers,
    int FailedTransfers,
    int RejectedTransfers,
    int CancelledTransfers,
    int PendingTransfers,
    int InProgressTransfers,
    int IncomingTransfers,
    int OutgoingTransfers,
    long BytesReceived,
    long BytesSent,
    long TotalFilesTransferred,
    double? AverageDurationSeconds,
    double? AverageSpeedBytesPerSecond,
    double? CompletionRatePercent
);

public sealed record DeviceActivityRow(
    Guid? DeviceId,
    string DeviceName,
    int Transfers,
    int CompletedTransfers,
    long BytesSent,
    long BytesReceived,
    DateTime? LastSuccessfulTransferAtUtc
);

public sealed record FileTypeRow(string Extension, int Files, long TotalBytes, double AverageFileBytes);

public sealed record TimeSeriesRow(DateTime PeriodStartUtc, int Transfers, int Incoming, int Outgoing, long Bytes);

public sealed record FailedTransferRow(
    Guid Id,
    string RemoteDeviceName,
    string Direction,
    DateTime CreatedAtUtc,
    long TotalBytes,
    long TransferredBytes,
    string? ErrorMessage
);

/// <summary>
/// Reporting queries over the persisted transfer history. Aggregation runs in SQL wherever
/// SQLite can express it; ranges must be supplied for meaningful volume reports.
/// </summary>
public sealed class ReportService(IDbContextFactory<LanternDbContext> factory)
{
    public async Task<TransferSummary> GetSummaryAsync(ReportRange range, CancellationToken token = default)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfers = Filter(context, range);
        var byStatus = await transfers
            .GroupBy(transfer => transfer.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(token)
            .ConfigureAwait(false);
        var byDirection = await transfers
            .GroupBy(transfer => transfer.Direction)
            .Select(group => new
            {
                Direction = group.Key,
                Count = group.Count(),
                // Volume statistics count successful deliveries only; partial bytes from
                // failed or cancelled transfers would overstate the real traffic.
                Bytes = group
                    .Where(candidate => candidate.Status == TransferRecordStatus.Completed)
                    .Sum(candidate => candidate.TransferredBytes),
            })
            .ToListAsync(token)
            .ConfigureAwait(false);
        var files = await transfers
            .Where(transfer => transfer.Status == TransferRecordStatus.Completed)
            .SelectMany(transfer => transfer.Files)
            .CountAsync(token)
            .ConfigureAwait(false);
        // Duration and speed need both endpoints; SQLite cannot translate TimeSpan arithmetic,
        // so the (start, end) pairs of completed transfers are aggregated here.
        var durations = await transfers
            .Where(transfer =>
                transfer.Status == TransferRecordStatus.Completed
                && transfer.StartedAtUtc != null
                && transfer.CompletedAtUtc != null
            )
            .Select(transfer => new { transfer.StartedAtUtc, transfer.CompletedAtUtc, transfer.TotalBytes })
            .ToListAsync(token)
            .ConfigureAwait(false);
        double? averageDurationSeconds;
        if (durations.Count == 0)
        {
            averageDurationSeconds = null;
        }
        else
        {
            var value = durations.Average(item => (item.CompletedAtUtc!.Value - item.StartedAtUtc!.Value).TotalSeconds);
            averageDurationSeconds = value < 0 ? null : value;
        }
        double? averageSpeed;
        if (durations.Count == 0)
        {
            averageSpeed = null;
        }
        else
        {
            var candidates = durations
                .Where(item => item.TotalBytes > 0)
                .Select(item => item.TotalBytes / Math.Max(0.001, (item.CompletedAtUtc!.Value - item.StartedAtUtc!.Value).TotalSeconds))
                .ToList();
            averageSpeed = candidates.Count == 0 ? null : candidates.Average();
        }
        int Count(TransferRecordStatus status) => byStatus.FirstOrDefault(item => item.Status == status)?.Count ?? 0;
        long Bytes(TransferRecordDirection direction) => byDirection.FirstOrDefault(item => item.Direction == direction)?.Bytes ?? 0;
        int DirectionCount(TransferRecordDirection direction) => byDirection.FirstOrDefault(item => item.Direction == direction)?.Count ?? 0;
        var terminal = Count(TransferRecordStatus.Completed)
            + Count(TransferRecordStatus.Failed)
            + Count(TransferRecordStatus.Cancelled)
            + Count(TransferRecordStatus.Rejected);
        return new TransferSummary(
            byStatus.Sum(item => item.Count),
            Count(TransferRecordStatus.Completed),
            Count(TransferRecordStatus.Failed),
            Count(TransferRecordStatus.Rejected),
            Count(TransferRecordStatus.Cancelled),
            Count(TransferRecordStatus.Pending),
            Count(TransferRecordStatus.Accepted) + Count(TransferRecordStatus.InProgress),
            DirectionCount(TransferRecordDirection.Incoming),
            DirectionCount(TransferRecordDirection.Outgoing),
            Bytes(TransferRecordDirection.Incoming),
            Bytes(TransferRecordDirection.Outgoing),
            files,
            averageDurationSeconds,
            averageSpeed,
            terminal == 0 ? null : 100.0 * Count(TransferRecordStatus.Completed) / terminal
        );
    }

    public async Task<IReadOnlyList<DeviceActivityRow>> GetDeviceActivityAsync(
        ReportRange range,
        int maximumRows = 50,
        CancellationToken token = default
    )
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfers = Filter(context, range);
        var groups = await transfers
            .GroupBy(transfer => new { transfer.RemoteDeviceId, transfer.RemoteDeviceName })
            .Select(group => new
            {
                group.Key.RemoteDeviceId,
                group.Key.RemoteDeviceName,
                Transfers = group.Count(),
                Completed = group.Count(candidate => candidate.Status == TransferRecordStatus.Completed),
                BytesSent = group
                    .Where(candidate => candidate.Direction == TransferRecordDirection.Outgoing && candidate.Status == TransferRecordStatus.Completed)
                    .Sum(candidate => (long?)candidate.TransferredBytes) ?? 0,
                BytesReceived = group
                    .Where(candidate => candidate.Direction == TransferRecordDirection.Incoming && candidate.Status == TransferRecordStatus.Completed)
                    .Sum(candidate => (long?)candidate.TransferredBytes) ?? 0,
                LastSuccess = group
                    .Where(candidate => candidate.Status == TransferRecordStatus.Completed)
                    .Max(candidate => (DateTime?)candidate.CompletedAtUtc),
            })
            .OrderByDescending(item => item.Transfers)
            .ThenByDescending(item => item.BytesSent + item.BytesReceived)
            .Take(maximumRows)
            .ToListAsync(token)
            .ConfigureAwait(false);
        return groups
            .Select(item => new DeviceActivityRow(
                item.RemoteDeviceId,
                item.RemoteDeviceName,
                item.Transfers,
                item.Completed,
                item.BytesSent,
                item.BytesReceived,
                item.LastSuccess
            ))
            .ToList();
    }

    public async Task<IReadOnlyList<FileTypeRow>> GetFileTypeDistributionAsync(
        ReportRange range,
        int maximumRows = 25,
        CancellationToken token = default
    )
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfers = Filter(context, range);
        // Extension parsing is not translatable to SQLite; pull only the two needed columns
        // of completed transfers in the requested range, then normalize and aggregate here.
        var files = await transfers
            .Where(transfer => transfer.Status == TransferRecordStatus.Completed)
            .SelectMany(transfer => transfer.Files)
            .Select(file => new { file.FileName, file.FileSize })
            .ToListAsync(token)
            .ConfigureAwait(false);
        return files
            .Select(file => (Extension: NormalizeExtension(file.FileName), file.FileSize))
            .GroupBy(item => item.Extension)
            .Select(group => new FileTypeRow(
                group.Key,
                group.Count(),
                group.Sum(item => item.FileSize),
                group.Average(item => (double)item.FileSize)
            ))
            .OrderByDescending(row => row.TotalBytes)
            .ThenByDescending(row => row.Files)
            .Take(maximumRows)
            .ToList();
    }

    public async Task<IReadOnlyList<TimeSeriesRow>> GetVolumeOverTimeAsync(
        ReportRange range,
        TimeBucket bucket,
        CancellationToken token = default
    )
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfers = Filter(context, range);
        // Bucket keys are computed in memory: SQLite cannot translate custom date grouping,
        // so only the minimal columns are fetched and the range is filtered in SQL first.
        var rows = await transfers
            .Select(transfer => new
            {
                transfer.Direction,
                transfer.TotalBytes,
                transfer.TransferredBytes,
                transfer.Status,
                transfer.CreatedAtUtc,
            })
            .ToListAsync(token)
            .ConfigureAwait(false);
        return rows
            .Select(row => new
            {
                row.Direction,
                row.TotalBytes,
                row.TransferredBytes,
                row.Status,
                Bucket = BucketStart(row.CreatedAtUtc, bucket),
            })
            .GroupBy(row => row.Bucket)
            .Select(group => new TimeSeriesRow(
                group.Key,
                group.Count(),
                group.Count(row => row.Direction == TransferRecordDirection.Incoming),
                group.Count(row => row.Direction == TransferRecordDirection.Outgoing),
                group.Where(row => row.Status == TransferRecordStatus.Completed).Sum(row => row.TransferredBytes)
            ))
            .OrderBy(row => row.PeriodStartUtc)
            .ToList();
    }

    private static DateTime BucketStart(DateTime timestamp, TimeBucket bucket)
    {
        var date = timestamp.Date;
        return bucket switch
        {
            TimeBucket.Week => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
            TimeBucket.Month => new DateTime(date.Year, date.Month, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => date,
        };
    }

    public async Task<IReadOnlyList<FailedTransferRow>> GetFailedTransfersAsync(
        ReportRange range,
        int maximumRows = 200,
        CancellationToken token = default
    )
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var transfers = Filter(context, range)
            .Where(transfer => transfer.Status == TransferRecordStatus.Failed)
            .OrderByDescending(transfer => transfer.CreatedAtUtc)
            .Take(maximumRows);
        return await transfers
            .Select(transfer => new FailedTransferRow(
                transfer.Id,
                transfer.RemoteDeviceName,
                transfer.Direction == TransferRecordDirection.Incoming ? "Incoming" : "Outgoing",
                transfer.CreatedAtUtc,
                transfer.TotalBytes,
                transfer.TransferredBytes,
                transfer.ErrorMessage
            ))
            .ToListAsync(token)
            .ConfigureAwait(false);
    }

    private static IQueryable<TransferEntity> Filter(LanternDbContext context, ReportRange range)
    {
        var query = context.Transfers.AsNoTracking().AsQueryable();
        if (range.FromUtc.HasValue) query = query.Where(transfer => transfer.CreatedAtUtc >= range.FromUtc.Value);
        if (range.ToUtc.HasValue) query = query.Where(transfer => transfer.CreatedAtUtc < range.ToUtc.Value);
        return query;
    }

    private static string NormalizeExtension(string fileName)
    {
        var leaf = fileName.Replace('/', Path.DirectorySeparatorChar);
        leaf = Path.GetFileName(leaf);
        var extension = Path.GetExtension(leaf);
        return string.IsNullOrEmpty(extension) ? "(no extension)" : extension.ToLowerInvariant();
    }
}

public enum TimeBucket
{
    Day,
    Week,
    Month,
}

public readonly record struct ReportRange(DateTime? FromUtc, DateTime? ToUtc)
{
    public static readonly ReportRange All = new(null, null);
}

using System.Diagnostics;
using Lantern.Application;
using Lantern.Data;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Harness;

/// <summary>
/// Synthetic data generation and reproducible database measurements for the SQLite history.
/// Synthetic records are only ever written to the data directory passed on the command
/// line (or a temporary directory); the tool never touches an unspecified database.
/// </summary>
internal static class DatabasePerformance
{
    private static readonly string[] Extensions = [".pdf", ".jpg", ".png", ".mp4", ".zip", ".docx", ".txt", ".mp3", ".exe", ""];
    private static readonly string[] DeviceNames = ["Attic PC", "Studio workstation", "Kitchen laptop", "Basement server", "Garage rig", "Office desktop"];
    private static readonly string[] FailureReasons = ["The connection was lost.", "The recipient rejected the transfer.", "Hash mismatch after download.", "The source file disappeared.", "Disk full while writing."];

    public static async Task<int> SeedAsync(string[] args)
    {
        if (args.Length is < 2 or > 3) throw new ArgumentException("seed requires a data directory and a transfer count.");
        var directory = Path.GetFullPath(args[1]);
        var count = int.Parse(args[2]);
        Directory.CreateDirectory(directory);
        await using var application = LanternApplication.Open(directory);
        await DatabaseInitializer.InitializeAsync(application.Database);
        var watch = Stopwatch.StartNew();
        var inserted = await SeedAsync(application.Database, count);
        watch.Stop();
        Console.WriteLine($"Inserted {inserted} synthetic transfers (with devices, files and events) in {watch.Elapsed.TotalSeconds:0.##} s.");
        Console.WriteLine($"Database: {application.DatabaseLocation}");
        return 0;
    }

    /// <summary>Generates realistic records directly through the context factory.</summary>
    public static async Task<int> SeedAsync(IDbContextFactory<LanternDbContext> factory, int transfers)
    {
        var random = Random.Shared;
        var now = DateTime.UtcNow;
        await using (var setup = await factory.CreateDbContextAsync())
        {
            if (await setup.Devices.AnyAsync()) return transfers; // Seeding is idempotent per database.
            setup.Devices.AddRange(DeviceNames
                .Select((name, index) => new DeviceEntity
                {
                    Id = Guid.NewGuid(),
                    AdvertisedName = name,
                    CustomName = index == 0 ? "studio (editing)" : null,
                    LastKnownIpAddress = $"192.168.1.{20 + index}",
                    LastKnownPort = 52846,
                    IsFavorite = index < 2,
                    FirstSeenAtUtc = now.AddDays(-90),
                    LastSeenAtUtc = now.AddDays(-Random.Shared.Next(0, 30)),
                    CreatedAtUtc = now.AddDays(-90),
                    UpdatedAtUtc = now.AddDays(-1),
                }));
            await setup.SaveChangesAsync();
        }
        DeviceEntity[] devices;
        await using (var context = await factory.CreateDbContextAsync())
            devices = await context.Devices.AsNoTracking().ToArrayAsync();
        var statuses = new[]
        {
            (TransferRecordStatus.Completed, 62),
            (TransferRecordStatus.Failed, 12),
            (TransferRecordStatus.Cancelled, 8),
            (TransferRecordStatus.Rejected, 8),
            (TransferRecordStatus.Pending, 5),
            (TransferRecordStatus.InProgress, 5),
        };
        var statusBag = statuses
            .SelectMany(entry => Enumerable.Repeat(entry.Item1, entry.Item2))
            .ToArray();
        var knownIds = new List<Guid>(capacity: Math.Min(transfers, 10_000));
        var batch = new List<TransferEntity>(Math.Min(transfers, 500));
        for (var index = 0; index < transfers; index++)
        {
            if (batch.Count == 500)
            {
                await InsertBatchAsync(factory, batch);
                batch.Clear();
            }
            var device = devices[random.Next(devices.Length)];
            var direction = random.Next(2) == 0 ? TransferRecordDirection.Incoming : TransferRecordDirection.Outgoing;
            var status = statusBag[random.Next(statusBag.Length)];
            var createdAt = now.AddDays(-random.Next(0, 180)).AddMinutes(random.Next(0, 24 * 60));
            var fileCount = random.Next(1, 6);
            var totalBytes = 0L;
            var files = new List<TransferFileEntity>(fileCount);
            for (var fileIndex = 0; fileIndex < fileCount; fileIndex++)
            {
                var size = random.Next(0, 80_000_000);
                totalBytes += size;
                var extension = Extensions[random.Next(Extensions.Length)];
                files.Add(new TransferFileEntity
                {
                    FileName = $"report-{index:000000}-{fileIndex}{extension}",
                    FileSize = size,
                    FileHash = status == TransferRecordStatus.Completed ? Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") : null,
                    LocalPath = status == TransferRecordStatus.Completed && direction == TransferRecordDirection.Incoming
                        ? Path.Combine(@"C:\Users\demo\Downloads\Lantern", $"report-{index:000000}-{fileIndex}{extension}")
                        : null,
                    TransferredBytes = status is TransferRecordStatus.Completed ? size
                        : status is TransferRecordStatus.Failed ? size / 2
                        : 0,
                    Status = status == TransferRecordStatus.Completed
                        ? TransferRecordFileStatus.Completed
                        : status is TransferRecordStatus.Pending or TransferRecordStatus.InProgress
                            ? TransferRecordFileStatus.Pending
                            : TransferRecordFileStatus.Failed,
                });
            }
            var transferred = status == TransferRecordStatus.Completed ? totalBytes
                : status is TransferRecordStatus.Failed or TransferRecordStatus.Cancelled ? totalBytes / 3
                : status == TransferRecordStatus.Rejected ? 0
                : totalBytes / 2;
            // Retries link to an already-generated transfer so the self-FK always resolves.
            var retryOf = status == TransferRecordStatus.Failed && knownIds.Count > 50 && random.Next(4) == 0
                ? knownIds[random.Next(knownIds.Count)]
                : (Guid?)null;
            var transfer = new TransferEntity
            {
                Id = Guid.NewGuid(),
                RemoteDeviceId = device.Id,
                RemoteDeviceName = device.DisplayName,
                RemoteDeviceIp = device.LastKnownIpAddress,
                Direction = direction,
                Status = status,
                RetryOfTransferId = retryOf,
                CreatedAtUtc = createdAt,
                StartedAtUtc = status is not (TransferRecordStatus.Pending or TransferRecordStatus.Rejected) ? createdAt.AddSeconds(2) : null,
                CompletedAtUtc = status is TransferRecordStatus.Completed or TransferRecordStatus.Failed or TransferRecordStatus.Cancelled
                    ? createdAt.AddSeconds(2 + random.Next(5, 600))
                    : null,
                TotalBytes = totalBytes,
                TransferredBytes = transferred,
                ErrorMessage = status == TransferRecordStatus.Failed ? FailureReasons[random.Next(FailureReasons.Length)] : null,
                DestinationDirectory = direction == TransferRecordDirection.Incoming ? @"C:\Users\demo\Downloads\Lantern" : null,
                Files = files,
                Events = [],
            };
            transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.TransferCreated, OccurredAtUtc = createdAt, Description = "Prepared by the synthetic generator." });
            if (status != TransferRecordStatus.Pending)
                transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.TransferRequested, OccurredAtUtc = createdAt.AddSeconds(1), Description = "Requested." });
            if (status is TransferRecordStatus.Completed or TransferRecordStatus.Failed or TransferRecordStatus.Cancelled)
            {
                transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.TransferStarted, OccurredAtUtc = createdAt.AddSeconds(2) });
                transfer.Events.Add(new TransferEventEntity
                {
                    EventType = status switch
                    {
                        TransferRecordStatus.Completed => TransferEventType.TransferCompleted,
                        TransferRecordStatus.Failed => TransferEventType.TransferFailed,
                        _ => TransferEventType.TransferCancelled,
                    },
                    OccurredAtUtc = transfer.CompletedAtUtc!.Value,
                    Description = status == TransferRecordStatus.Completed ? "All files verified with SHA-256." : null,
                });
            }
            batch.Add(transfer);
            knownIds.Add(transfer.Id);
        }
        if (batch.Count > 0) await InsertBatchAsync(factory, batch);
        return transfers;
    }

    private static async Task InsertBatchAsync(IDbContextFactory<LanternDbContext> factory, List<TransferEntity> batch)
    {
        await using var context = await factory.CreateDbContextAsync();
        context.Transfers.AddRange(batch);
        await context.SaveChangesAsync();
    }

    public static async Task<int> BenchmarkAsync(string[] args)
    {
        var size = args.Length >= 2 ? int.Parse(args[1]) : 1000;
        if (size is < 1 or > 200_000) throw new ArgumentException("dbperf accepts 1–200000 transfers.");
        var root = Path.Combine(Path.GetTempPath(), "lantern-dbperf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "lantern.db");
            var factory = new LanternDbContextFactory(databasePath);
            await DatabaseInitializer.InitializeAsync(factory);
            var seedWatch = Stopwatch.StartNew();
            await SeedAsync(factory, size);
            seedWatch.Stop();
            DeviceEntity[] devices;
            await using (var context = await factory.CreateDbContextAsync())
                devices = await context.Devices.AsNoTracking().ToArrayAsync();

            Console.WriteLine($"Dataset: {size} transfers (with files and events), {devices.Length} devices. Seeded in {seedWatch.Elapsed.TotalSeconds:0.##} s.");
            var service = new TransferHistoryService(factory);
            var reports = new ReportService(factory);
            var all = ReportRange.All;
            var recent = new ReportRange(DateTime.UtcNow.AddDays(-30), DateTime.MaxValue);

            await MeasureAsync("Initial history load (100 rows)", 5, async () =>
            {
                var page = await service.SearchAsync(new TransferHistoryFilter(Take: 100));
                return page.Items.Count;
            });
            await MeasureAsync("Search by filename", 5, async () =>
            {
                var page = await service.SearchAsync(new TransferHistoryFilter(Search: "report-0001", Take: 100));
                return page.TotalCount;
            });
            await MeasureAsync("Filter by status (Completed)", 5, async () =>
            {
                var page = await service.SearchAsync(new TransferHistoryFilter(Status: TransferRecordStatus.Completed, Take: 100));
                return page.TotalCount;
            });
            await MeasureAsync("Filter by date (last 30 days)", 5, async () =>
            {
                var page = await service.SearchAsync(new TransferHistoryFilter(FromUtc: recent.FromUtc, Take: 100));
                return page.TotalCount;
            });
            await MeasureAsync("Sort by size", 5, async () =>
            {
                var page = await service.SearchAsync(new TransferHistoryFilter(Sort: TransferHistorySort.LargestFirst, Take: 100));
                return page.Items.Count;
            });
            await MeasureAsync("Transfer summary report", 5, async () =>
            {
                var summary = await reports.GetSummaryAsync(all);
                return summary.TotalTransfers;
            });
            await MeasureAsync("Device activity report", 5, async () =>
            {
                var rows = await reports.GetDeviceActivityAsync(all);
                return rows.Count;
            });
            await MeasureAsync("File type aggregation", 5, async () =>
            {
                var rows = await reports.GetFileTypeDistributionAsync(all);
                return rows.Count;
            });
            await MeasureAsync("Daily volume aggregation", 5, async () =>
            {
                var rows = await reports.GetVolumeOverTimeAsync(all, TimeBucket.Day);
                return rows.Count;
            });
            await MeasureAsync("Transfer insert (10 files, 12 events)", 20, async () =>
            {
                await using var context = await factory.CreateDbContextAsync();
                var transfer = NewTransfer(devices[0], TransferRecordStatus.Completed, DateTime.UtcNow, fileCount: 10);
                for (var index = 0; index < 12; index++)
                    transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.FileCompleted, OccurredAtUtc = DateTime.UtcNow, Description = $"Event {index}" });
                context.Transfers.Add(transfer);
                await context.SaveChangesAsync();
                return transfer.Files.Count;
            });
            await MeasureAsync("Transfer metadata update", 20, async () =>
            {
                await using var context = await factory.CreateDbContextAsync();
                var transfer = await context.Transfers.OrderBy(candidate => candidate.Id).FirstAsync();
                transfer.TransferredBytes += 1;
                await context.SaveChangesAsync();
                return 1;
            });
            await service.DisposeAsync();
            await using (var count = await factory.CreateDbContextAsync())
            {
                var transfers = await count.Transfers.CountAsync();
                var files = await count.TransferFiles.CountAsync();
                var events = await count.TransferEvents.CountAsync();
                Console.WriteLine($"Totals: {transfers} transfers, {files} files, {events} events.");
            }
            return 0;
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    /// <summary>Inspects an arbitrary SQLite file: tables, row counts and migration history.</summary>
    public static async Task<int> InspectFileAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("dbinfo requires a database file path.");
        var path = Path.GetFullPath(args[1]);
        if (!File.Exists(path))
        {
            Console.WriteLine($"No file at {path}.");
            return 1;
        }
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString()
        );
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        Console.WriteLine($"File: {path}");
        Console.WriteLine($"Tables: {(tables.Count == 0 ? "(none)" : string.Join(", ", tables))}");
        foreach (var table in tables.Where(candidate => candidate != "sqlite_sequence"))
        {
            await using var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM \"{table.Replace("\"", "\"\"")}\"";
            var rows = Convert.ToInt64(await count.ExecuteScalarAsync());
            var columns = new List<string>();
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "\"\"")}\")";
                await using var reader = await pragma.ExecuteReaderAsync();
                while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
            }
            Console.WriteLine($"  {table}: {rows} rows [{string.Join(", ", columns)}]");
        }
        if (tables.Contains("__EFMigrationsHistory"))
        {
            await using var history = connection.CreateCommand();
            history.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory ORDER BY MigrationId";
            await using var reader = await history.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                Console.WriteLine($"  History: {reader.GetString(0)} ({reader.GetString(1)})");
        }
        return 0;
    }

    /// <summary>Prints persisted database statistics for a data directory.</summary>
    public static async Task<int> InspectDatabaseAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("db requires a data directory.");
        await using var application = LanternApplication.Open(args[1]);
        await DatabaseInitializer.InitializeAsync(application.Database);
        if (!File.Exists(application.DatabaseLocation))
        {
            Console.WriteLine($"No database at {application.DatabaseLocation}.");
            return 1;
        }
        var reports = new ReportService(application.Database);
        var summary = await reports.GetSummaryAsync(ReportRange.All);
        Console.WriteLine($"Database: {application.DatabaseLocation}");
        Console.WriteLine(
            $"Transfers: {summary.TotalTransfers} (completed {summary.CompletedTransfers}, failed {summary.FailedTransfers}, " +
            $"cancelled {summary.CancelledTransfers}, rejected {summary.RejectedTransfers}, pending {summary.PendingTransfers}, in progress {summary.InProgressTransfers})");
        Console.WriteLine($"Incoming: {summary.IncomingTransfers}, outgoing: {summary.OutgoingTransfers}.");
        Console.WriteLine($"Files transferred: {summary.TotalFilesTransferred}; bytes sent {summary.BytesSent}, received {summary.BytesReceived}.");
        return 0;
    }

    private static TransferEntity NewTransfer(DeviceEntity device, TransferRecordStatus status, DateTime createdAt, int fileCount)
    {
        var transfer = new TransferEntity
        {
            Id = Guid.NewGuid(),
            RemoteDeviceId = device.Id,
            RemoteDeviceName = device.DisplayName,
            RemoteDeviceIp = device.LastKnownIpAddress,
            Direction = TransferRecordDirection.Outgoing,
            Status = status,
            CreatedAtUtc = createdAt,
            StartedAtUtc = createdAt,
            CompletedAtUtc = createdAt.AddSeconds(30),
            TotalBytes = fileCount * 1000,
            TransferredBytes = fileCount * 1000,
        };
        for (var index = 0; index < fileCount; index++)
            transfer.Files.Add(new TransferFileEntity
            {
                FileName = $"bench-{index}.bin",
                FileSize = 1000,
                Status = TransferRecordFileStatus.Completed,
            });
        return transfer;
    }

    private static async Task MeasureAsync(string label, int iterations, Func<Task<int>> action)
    {
        await action(); // Warm-up (first-hit includes JIT and query plan caching).
        var watch = Stopwatch.StartNew();
        var last = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
            last = await action();
        watch.Stop();
        Console.WriteLine($"{label}: {watch.Elapsed.TotalMilliseconds / iterations,8:0.00} ms average over {iterations} iterations (last result {last}).");
    }
}

using Lantern.Data;
using Lantern.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace Lantern.Tests;

/// <summary>Shared in-memory SQLite database for relational tests. The open connection
/// keeps the database alive across short-lived contexts, so real SQLite behavior and
/// constraints are exercised instead of the in-memory EF provider.</summary>
internal sealed class TestDatabase : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    private TestDatabase(SqliteConnection connection, IDbContextFactory<LanternDbContext> factory)
    {
        _connection = connection;
        Factory = factory;
    }

    public IDbContextFactory<LanternDbContext> Factory { get; }

    public static TestDatabase Create()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<LanternDbContext>()
            .UseSqlite(connection)
            .Options;
        return new TestDatabase(connection, new TestDbContextFactory(options));
    }

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await using var context = await Factory.CreateDbContextAsync(token);
        await context.Database.MigrateAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
    }

    private sealed class TestDbContextFactory(DbContextOptions<LanternDbContext> options)
        : IDbContextFactory<LanternDbContext>
    {
        public LanternDbContext CreateDbContext() => new(options);
    }
}

public sealed class DatabaseTests : IAsyncLifetime
{
    private TestDatabase _database = null!;

    public async Task InitializeAsync()
    {
        _database = TestDatabase.Create();
        await _database.InitializeAsync();
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    private static DeviceEntity Device(Guid id, string name = "Kitchen PC", string ip = "192.168.1.20") =>
        new()
        {
            Id = id,
            AdvertisedName = name,
            LastKnownIpAddress = ip,
            LastKnownPort = 52846,
            FirstSeenAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            LastSeenAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            CreatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            UpdatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

    private static TransferEntity Transfer(Guid id, Guid deviceId, TransferRecordStatus status, DateTime createdAt) =>
        new()
        {
            Id = id,
            RemoteDeviceId = deviceId,
            RemoteDeviceName = "Kitchen PC",
            RemoteDeviceIp = "192.168.1.20",
            Direction = TransferRecordDirection.Outgoing,
            Status = status,
            CreatedAtUtc = createdAt,
            TotalBytes = 500,
            TransferredBytes = status == TransferRecordStatus.Completed ? 500 : 100,
        };

    [Fact]
    public async Task Migration_CreatesAllFourTables()
    {
        await using var context = await _database.Factory.CreateDbContextAsync();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        Assert.Contains("Devices", names);
        Assert.Contains("Transfers", names);
        Assert.Contains("TransferFiles", names);
        Assert.Contains("TransferEvents", names);
    }

    [Fact]
    public async Task Migration_IsIdempotent()
    {
        await using var context = await _database.Factory.CreateDbContextAsync();
        var first = (await context.Database.GetAppliedMigrationsAsync()).Count();
        await context.Database.MigrateAsync();
        var second = (await context.Database.GetAppliedMigrationsAsync()).Count();
        Assert.Equal(first, second);
    }
    [Fact]
    public async Task Relationships_LinkDevicesTransfersFilesAndEvents()
    {
        var device = Device(Guid.NewGuid());
        var transfer = Transfer(Guid.NewGuid(), device.Id, TransferRecordStatus.Completed, DateTime.UtcNow);
        transfer.Files.Add(new TransferFileEntity { FileName = "docs/report.txt", FileSize = 100, Status = TransferRecordFileStatus.Completed });
        transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.TransferCompleted, OccurredAtUtc = DateTime.UtcNow });
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Devices.Add(device);
            context.Transfers.Add(transfer);
            await context.SaveChangesAsync();
        }
        await using var verify = await _database.Factory.CreateDbContextAsync();
        var loaded = await verify
            .Transfers
            .Include(candidate => candidate.RemoteDevice)
            .Include(candidate => candidate.Files)
            .Include(candidate => candidate.Events)
            .SingleAsync();
        Assert.Equal(device.Id, loaded.RemoteDevice!.Id);
        Assert.Single(loaded.Files);
        Assert.Single(loaded.Events);
    }

    [Fact]
    public async Task ForgettingDevice_PreservesHistoricalTransfers()
    {
        var device = Device(Guid.NewGuid());
        var transfer = Transfer(Guid.NewGuid(), device.Id, TransferRecordStatus.Completed, DateTime.UtcNow);
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Devices.Add(device);
            context.Transfers.Add(transfer);
            await context.SaveChangesAsync();
        }
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            var rows = await context.Devices.Where(candidate => candidate.Id == device.Id).ExecuteDeleteAsync();
            Assert.Equal(1, rows);
        }
        await using var verify = await _database.Factory.CreateDbContextAsync();
        var preserved = await verify.Transfers.Include(candidate => candidate.Files).SingleAsync();
        Assert.Null(preserved.RemoteDeviceId);
        Assert.Equal("Kitchen PC", preserved.RemoteDeviceName);
    }

    [Fact]
    public async Task DeletingTransfer_CascadesFilesAndEvents()
    {
        var transfer = Transfer(Guid.NewGuid(), Guid.Empty, TransferRecordStatus.Failed, DateTime.UtcNow);
        transfer.RemoteDeviceId = null;
        transfer.Files.Add(new TransferFileEntity { FileName = "a.bin", FileSize = 1, Status = TransferRecordFileStatus.Failed });
        transfer.Events.Add(new TransferEventEntity { EventType = TransferEventType.TransferFailed, OccurredAtUtc = DateTime.UtcNow });
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Transfers.Add(transfer);
            await context.SaveChangesAsync();
        }
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            var rows = await context.Transfers.ExecuteDeleteAsync();
            Assert.Equal(1, rows);
        }
        await using var verify = await _database.Factory.CreateDbContextAsync();
        Assert.Empty(await verify.TransferFiles.ToListAsync());
        Assert.Empty(await verify.TransferEvents.ToListAsync());
    }

    [Fact]
    public async Task DateRangeQueries_FilterOnUtcTimestamps()
    {
        var early = Transfer(Guid.NewGuid(), Guid.Empty, TransferRecordStatus.Completed, new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc));
        var late = Transfer(Guid.NewGuid(), Guid.Empty, TransferRecordStatus.Completed, new DateTime(2026, 3, 15, 8, 30, 0, DateTimeKind.Utc));
        early.RemoteDeviceId = late.RemoteDeviceId = null;
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Transfers.AddRange(early, late);
            await context.SaveChangesAsync();
        }
        await using var verify = await _database.Factory.CreateDbContextAsync();
        var february = await verify
            .Transfers
            .Where(candidate => candidate.CreatedAtUtc >= new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
            .Where(candidate => candidate.CreatedAtUtc < new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc))
            .ToListAsync();
        Assert.Single(february);
        Assert.Equal(early.Id, february[0].Id);
    }

    [Fact]
    public async Task StatusAndDirectionIndexes_SupportFilteredQueries()
    {
        var completed = Transfer(Guid.NewGuid(), Guid.Empty, TransferRecordStatus.Completed, DateTime.UtcNow);
        var failed = Transfer(Guid.NewGuid(), Guid.Empty, TransferRecordStatus.Failed, DateTime.UtcNow);
        failed.Direction = TransferRecordDirection.Incoming;
        completed.RemoteDeviceId = failed.RemoteDeviceId = null;
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Transfers.AddRange(completed, failed);
            await context.SaveChangesAsync();
        }
        await using var verify = await _database.Factory.CreateDbContextAsync();
        var failedIncoming = await verify
            .Transfers
            .Where(candidate => candidate.Status == TransferRecordStatus.Failed)
            .Where(candidate => candidate.Direction == TransferRecordDirection.Incoming)
            .ToListAsync();
        Assert.Single(failedIncoming);
        Assert.Equal(failed.Id, failedIncoming[0].Id);
    }
}

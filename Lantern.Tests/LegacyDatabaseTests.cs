using Lantern.Data;
using Lantern.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lantern.Tests;

/// <summary>File-based initialization tests: fresh databases, restarts, and legacy
/// databases created by older Lantern builds with an incompatible schema.</summary>
public sealed class LegacyDatabaseTests : IDisposable
{
    private readonly string _path;

    public LegacyDatabaseTests() => _path = Path.Combine(
        Path.GetTempPath(),
        $"lantern-legacy-{Guid.NewGuid():N}",
        "lantern.db"
    );

    public void Dispose()
    {
        try { if (Directory.Exists(Path.GetDirectoryName(_path)!)) Directory.Delete(Path.GetDirectoryName(_path)!, true); }
        catch (IOException) { }
    }

    private LanternDbContextFactory Factory()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        return new(_path);
    }

    /// <summary>Creates the schema of an older Lantern build: same table names, different
    /// columns, plus migration-history rows whose IDs are unknown to the current assembly.</summary>
    private async Task CreateLegacySchemaAsync(bool withData)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Devices (
                Id TEXT PRIMARY KEY, AdvertisedName TEXT NOT NULL, LastKnownIpAddress TEXT NOT NULL,
                LastKnownPort INTEGER NOT NULL, FirstSeen TEXT NOT NULL, LastSeen TEXT NOT NULL,
                IsFavorite INTEGER NOT NULL, CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);
            CREATE TABLE Transfers (
                Id TEXT PRIMARY KEY, RemoteDeviceId TEXT, RemoteDeviceName TEXT NOT NULL,
                Direction INTEGER NOT NULL, Status INTEGER NOT NULL, CreatedAt TEXT NOT NULL,
                StartedAt TEXT, CompletedAt TEXT, TotalBytes INTEGER NOT NULL,
                TransferredBytes INTEGER NOT NULL, ErrorMessage TEXT, RetriedFromId TEXT,
                CONSTRAINT FK_Transfers_Devices FOREIGN KEY (RemoteDeviceId) REFERENCES Devices (Id));
            CREATE TABLE __EFMigrationsHistory (
                MigrationId TEXT NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY,
                ProductVersion TEXT NOT NULL);
            INSERT INTO __EFMigrationsHistory VALUES ('20260101000000_InitialCreate', '10.0.0');
            INSERT INTO __EFMigrationsHistory VALUES ('20260101000100_AddFileExtension', '10.0.0');
            """;
        await command.ExecuteNonQueryAsync();
        if (withData)
        {
            await using var seed = connection.CreateCommand();
            seed.CommandText = "INSERT INTO Devices VALUES ('8fd54a0e-38bd-4a2f-9e5c-1f0f28d5b111', 'old pc', '192.168.1.5', 52846, '2026-01-01', '2026-01-01', 0, '2026-01-01', '2026-01-01')";
            await seed.ExecuteNonQueryAsync();
        }
    }

    private async Task<List<string>> TableColumnsAsync(string table)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        var columns = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
        return columns;
    }

    [Fact]
    public async Task EmptyLegacyDatabase_IsRebuiltWithCurrentSchema()
    {
        await CreateLegacySchemaAsync(withData: false);
        await DatabaseInitializer.InitializeAsync(Factory());
        // The rebuilt schema matches the current entity model.
        var columns = await TableColumnsAsync("Transfers");
        Assert.Contains("StartedAtUtc", columns);
        Assert.Contains("RetryOfTransferId", columns);
        // The stale history is gone and the current migrations are recorded.
        await using var context = await Factory().CreateDbContextAsync();
        Assert.Equal(
            ["20261129094855_InitialCreate", "20261129104333_AddFileNameIndex"],
            await context.Database.GetAppliedMigrationsAsync()
        );
        // The rebuilt database is fully usable.
        context.Devices.Add(new DeviceEntity
        {
            Id = Guid.NewGuid(),
            AdvertisedName = "fresh",
            LastKnownIpAddress = "10.0.0.1",
            LastKnownPort = 52846,
            FirstSeenAtUtc = DateTime.UtcNow,
            LastSeenAtUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task LegacyDatabaseWithData_IsRefusedInsteadOfDestroyed()
    {
        await CreateLegacySchemaAsync(withData: true);
        var error = await Assert.ThrowsAsync<DatabaseUnavailableException>(
            () => DatabaseInitializer.InitializeAsync(Factory()));
        Assert.Contains(_path, error.Message);
        // The legacy file is untouched: its old column names are still there and data intact.
        var columns = await TableColumnsAsync("Devices");
        Assert.Contains("FirstSeen", columns);
        Assert.DoesNotContain("FirstSeenAtUtc", columns);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync();
        await using var count = connection.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM Devices";
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task FreshDatabase_InitializesOnceAndRepeatsSafely()
    {
        await DatabaseInitializer.InitializeAsync(Factory());
        await DatabaseInitializer.InitializeAsync(Factory()); // Restart must be a no-op, not a recreate.
        await using var context = await Factory().CreateDbContextAsync();
        Assert.Contains("StartedAtUtc", await TableColumnsAsync("Transfers"));
        Assert.Empty(await context.Transfers.ToListAsync());
    }
}

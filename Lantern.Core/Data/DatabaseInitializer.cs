using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data;

/// <summary>
/// Applies pending migrations exactly once per database file. Never destroys data:
/// a legacy database (created by an older Lantern build with an incompatible schema)
/// is rebuilt automatically only when it contains no rows; when it holds data the
/// startup fails with a message that names the file so the user can keep it.
/// </summary>
public static class DatabaseInitializer
{
    public static async Task InitializeAsync(IDbContextFactory<LanternDbContext> factory, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        try
        {
            await MigrateAsync(factory, token).ConfigureAwait(false);
            await using var maintenance = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await maintenance.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not DatabaseUnavailableException)
        {
            throw new DatabaseUnavailableException(
                "The Lantern database could not be opened or updated. The data folder may be locked or unreadable.",
                exception
            );
        }
    }

    private static async Task MigrateAsync(IDbContextFactory<LanternDbContext> factory, CancellationToken token)
    {
        try
        {
            await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await context.Database.MigrateAsync(token).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (IsTableAlreadyExists(exception))
        {
            // Pending migrations collided with tables that predate the current migration set:
            // the file was created by an older Lantern build (or another tool) with an
            // incompatible schema. Rebuild only if not a single row would be lost.
            var inventory = await InventoryAsync(factory, token).ConfigureAwait(false);
            if (inventory.TotalRows > 0)
                throw new DatabaseUnavailableException(
                    $"The database at '{inventory.Path}' was created by a different Lantern version and uses an incompatible schema. " +
                    "It contains data; move or rename the file (for example lantern-old.db) instead of letting Lantern replace it.",
                    exception
                );
            await DropAllTablesAsync(factory, token).ConfigureAwait(false);
            await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
            await context.Database.MigrateAsync(token).ConfigureAwait(false);
        }
    }

    private static bool IsTableAlreadyExists(SqliteException exception)
        => exception.SqliteErrorCode == 1
            && exception.SqliteExtendedErrorCode == 1
            && exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase);

    private sealed record DatabaseInventory(string Path, IReadOnlyList<(string Table, long Rows)> Tables)
    {
        public long TotalRows => Tables
            .Where(entry => entry.Table is not ("__EFMigrationsHistory" or "__EFMigrationsLock" or "sqlite_sequence"))
            .Sum(entry => entry.Rows);
    }

    private static async Task<DatabaseInventory> InventoryAsync(IDbContextFactory<LanternDbContext> factory, CancellationToken token)
    {
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        await connection.OpenAsync(token).ConfigureAwait(false);
        var tables = new List<(string, long)>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                tables.Add((reader.GetString(0), 0));
        }
        foreach (var entry in tables.ToList())
        {
            await using var count = connection.CreateCommand();
            count.CommandText = $"SELECT COUNT(*) FROM \"{entry.Item1.Replace("\"", "\"\"")}\"";
            tables[tables.IndexOf(entry)] = (entry.Item1, (long)(await count.ExecuteScalarAsync(token).ConfigureAwait(false))!);
        }
        return new DatabaseInventory(connection.DataSource, tables);
    }

    /// <summary>Removes every table (including stale migration history) from the database.
    /// Called only after confirming the database holds no user rows.</summary>
    private static async Task DropAllTablesAsync(IDbContextFactory<LanternDbContext> factory, CancellationToken token)
    {
        var inventory = await InventoryAsync(factory, token).ConfigureAwait(false);
        await using var context = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var connection = (SqliteConnection)context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        await using (var disable = connection.CreateCommand())
        {
            disable.Transaction = (SqliteTransaction)transaction;
            disable.CommandText = "PRAGMA foreign_keys = OFF";
            await disable.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        foreach (var (table, _) in inventory.Tables)
        {
            await using var drop = connection.CreateCommand();
            drop.Transaction = (SqliteTransaction)transaction;
            drop.CommandText = $"DROP TABLE IF EXISTS \"{table.Replace("\"", "\"\"")}\"";
            await drop.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await using (var enable = connection.CreateCommand())
        {
            enable.Transaction = (SqliteTransaction)transaction;
            enable.CommandText = "PRAGMA foreign_keys = ON";
            await enable.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }
}

/// <summary>Surfaced to the UI so startup can show a meaningful error instead of failing silently.</summary>
public sealed class DatabaseUnavailableException(string message, Exception inner) : Exception(message, inner);

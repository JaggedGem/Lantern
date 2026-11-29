using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Lantern.Data;

/// <summary>
/// Short-lived context factory. The application never holds a DbContext indefinitely;
/// services create a context per operation through this factory.
/// </summary>
public sealed class LanternDbContextFactory(string databasePath) : IDbContextFactory<LanternDbContext>
{
    public static string DefaultDatabasePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lantern",
            "lantern.db"
        );

    private readonly string _databasePath = Path.GetFullPath(databasePath);

    public LanternDbContext CreateDbContext()
    {
        var builder = new DbContextOptionsBuilder<LanternDbContext>();
        Configure(builder, _databasePath);
        return new LanternDbContext(builder.Options);
    }

    public Task<LanternDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(CreateDbContext());
    }

    public static void Configure(DbContextOptionsBuilder builder, string databasePath)
    {
        // Foreign keys and WAL. WAL keeps concurrent short reads/writes reliable and fast;
        // the -wal/-shm files live next to the database in the application-data directory.
        builder.UseSqlite(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
            }.ToString(),
            options => options.MigrationsAssembly(typeof(LanternDbContext).Assembly.FullName)
        );
    }

    /// <summary>
    /// Releases pooled SQLite connections so the database file (and its WAL sidecars) can be
    /// deleted or moved immediately after shutdown, e.g. by tests cleaning their directories.
    /// </summary>
    public void ClearPool()
    {
        var builder = new DbContextOptionsBuilder<LanternDbContext>();
        Configure(builder, _databasePath);
        // The connection string, not an open connection, identifies the pool.
        using var probe = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = _databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString()
        );
        SqliteConnection.ClearPool(probe);
    }
}

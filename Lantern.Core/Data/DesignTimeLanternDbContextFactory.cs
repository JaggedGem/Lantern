using System.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Lantern.Data;

/// <summary>Design-time factory for `dotnet ef` against the developer database location.</summary>
public sealed class DesignTimeLanternDbContextFactory : IDesignTimeDbContextFactory<LanternDbContext>
{
    public LanternDbContext CreateDbContext(string[] args)
    {
        var databasePath = args.Length > 0 ? args[0] : LanternDbContextFactory.DefaultDatabasePath;
        var builder = new DbContextOptionsBuilder<LanternDbContext>();
        LanternDbContextFactory.Configure(builder, Path.GetFullPath(databasePath));
        return new LanternDbContext(builder.Options);
    }
}

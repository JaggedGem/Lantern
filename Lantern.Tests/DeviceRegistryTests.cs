using System.Net;
using Lantern.Data;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lantern.Tests;

public sealed class DeviceRegistryTests : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DeviceRegistry _registry = null!;

    public async Task InitializeAsync()
    {
        _database = TestDatabase.Create();
        await _database.InitializeAsync();
        _registry = new DeviceRegistry(_database.Factory);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task FirstObservation_CreatesRecord_AndDuplicateDoesNotDuplicate()
    {
        var id = Guid.NewGuid();
        Assert.True(await _registry.UpsertObservationAsync(id, "Attic PC", "192.168.1.5", 50000, Utc(0)));
        Assert.False(await _registry.UpsertObservationAsync(id, "Attic PC", "192.168.1.5", 50000, Utc(30)));
        var devices = await _registry.SearchAsync();
        Assert.Single(devices);
    }

    [Fact]
    public async Task MetadataChanges_UpdateTheExistingRecord()
    {
        var id = Guid.NewGuid();
        await _registry.UpsertObservationAsync(id, "Attic PC", "192.168.1.5", 50000, Utc(0));
        await _registry.UpsertObservationAsync(id, "Attic-PC", "192.168.1.9", 50001, Utc(10));
        var device = await _registry.FindAsync(id);
        Assert.NotNull(device);
        Assert.Equal("Attic-PC", device!.AdvertisedName);
        Assert.Equal("192.168.1.9", device.LastKnownIpAddress);
        Assert.Equal(50001, device.LastKnownPort);
        Assert.Equal(Utc(10), device.LastSeenAtUtc);
    }

    [Fact]
    public async Task OfflineDevices_RemainInDatabase_AndRediscoverUpdatesThem()
    {
        var id = Guid.NewGuid();
        await _registry.UpsertObservationAsync(id, "Garage PC", "192.168.1.7", 50000, Utc(0));
        // The device leaves the network; nothing deletes the record.
        var offline = await _registry.FindAsync(id);
        Assert.NotNull(offline);
        // Days later it reappears on a different address.
        await _registry.UpsertObservationAsync(id, "Garage PC", "192.168.2.7", 50000, Utc(0, days: 3));
        var rediscovered = await _registry.FindAsync(id);
        Assert.Equal("192.168.2.7", rediscovered!.LastKnownIpAddress);
        Assert.Equal(Utc(0, days: 3), rediscovered.LastSeenAtUtc);
    }

    [Fact]
    public async Task Favorites_Rename_AndForget_WorkIndependentlyOfDiscovery()
    {
        var id = Guid.NewGuid();
        await _registry.UpsertObservationAsync(id, "Studio PC", "192.168.1.8", 50000, Utc(0));
        Assert.True(await _registry.SetFavoriteAsync(id, true));
        Assert.True(await _registry.SetCustomNameAsync(id, "Studio (editing rig)"));
        var favorites = await _registry.SearchAsync(favoritesOnly: true);
        Assert.Equal("Studio (editing rig)", Assert.Single(favorites).DisplayName);
        Assert.True(await _registry.SetCustomNameAsync(id, null));
        Assert.Equal("Studio PC", (await _registry.FindAsync(id))!.DisplayName);
        // Forgetting removes the saved entry only.
        Assert.True(await _registry.ForgetAsync(id));
        Assert.Null(await _registry.FindAsync(id));
        Assert.Empty(await _registry.SearchAsync());
    }

    [Fact]
    public async Task Search_MatchesNameAliasOrAddress()
    {
        await _registry.UpsertObservationAsync(Guid.NewGuid(), "alpha", "10.0.0.1", 1, Utc(0));
        await _registry.UpsertObservationAsync(Guid.NewGuid(), "beta", "10.0.0.2", 1, Utc(0));
        var device = await _registry.FindAsync((await _registry.SearchAsync("beta"))[0].Id);
        await _registry.SetCustomNameAsync(device!.Id, "gamma-alias");
        Assert.Single(await _registry.SearchAsync("gamma"));
        Assert.Single(await _registry.SearchAsync("10.0.0.1"));
        Assert.Single(await _registry.SearchAsync("alpha"));
        Assert.Equal(2, (await _registry.SearchAsync()).Count);
    }

    [Fact]
    public async Task Statistics_CountTransfersAndBytesPerDevice()
    {
        var id = Guid.NewGuid();
        await _registry.UpsertObservationAsync(id, "counted", "10.0.0.3", 1, Utc(0));
        await using var context = await _database.Factory.CreateDbContextAsync();
        context.Transfers.Add(new TransferEntity
        {
            Id = Guid.NewGuid(),
            RemoteDeviceId = id,
            RemoteDeviceName = "counted",
            Direction = TransferRecordDirection.Outgoing,
            Status = TransferRecordStatus.Completed,
            CreatedAtUtc = Utc(0),
            StartedAtUtc = Utc(0),
            CompletedAtUtc = Utc(1),
            TotalBytes = 400,
            TransferredBytes = 400,
        });
        context.Transfers.Add(new TransferEntity
        {
            Id = Guid.NewGuid(),
            RemoteDeviceId = id,
            RemoteDeviceName = "counted",
            Direction = TransferRecordDirection.Incoming,
            Status = TransferRecordStatus.Completed,
            CreatedAtUtc = Utc(2),
            StartedAtUtc = Utc(2),
            CompletedAtUtc = Utc(3),
            TotalBytes = 600,
            TransferredBytes = 600,
        });
        context.Transfers.Add(new TransferEntity
        {
            Id = Guid.NewGuid(),
            RemoteDeviceId = id,
            RemoteDeviceName = "counted",
            Direction = TransferRecordDirection.Incoming,
            Status = TransferRecordStatus.Failed,
            CreatedAtUtc = Utc(4),
            TotalBytes = 50,
            TransferredBytes = 10,
        });
        await context.SaveChangesAsync();
        var statistics = await _registry.GetStatisticsAsync(id);
        Assert.NotNull(statistics);
        Assert.Equal(3, statistics!.TotalTransfers);
        Assert.Equal(2, statistics.CompletedTransfers);
        Assert.Equal(400, statistics.BytesSent);
        Assert.Equal(600, statistics.BytesReceived);
        Assert.Equal(Utc(3), statistics.LastSuccessfulTransferAtUtc);
    }

    private static DateTime Utc(int seconds, int days = 0) =>
        new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds).AddDays(days);
}

public sealed class DevicePersistenceServiceTests : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private DevicePersistenceService _service = null!;

    public async Task InitializeAsync()
    {
        _database = TestDatabase.Create();
        await _database.InitializeAsync();
        _service = new DevicePersistenceService(_database.Factory, lastSeenWriteInterval: TimeSpan.FromSeconds(60));
    }

    public async Task DisposeAsync() => await _service.DisposeAsync();

    [Fact]
    public async Task Observations_AreQueuedAndPersisted_WithThrottledHeartbeats()
    {
        var id = Guid.NewGuid();
        _service.Observe(Observe(id, 0));
        _service.Observe(Observe(id, 1));
        _service.Observe(Observe(id, 2));
        await _service.StopAsync();
        var devices = await new DeviceRegistry(_database.Factory).SearchAsync();
        Assert.Single(devices);
        Assert.Equal(Utc(2), devices[0].LastSeenAtUtc);
    }

    [Fact]
    public async Task MetadataChange_PersistsImmediately_EvenWithinThrottleWindow()
    {
        var id = Guid.NewGuid();
        _service.Observe(Observe(id, 0, ip: "10.0.0.9"));
        _service.Observe(Observe(id, 1, ip: "10.0.0.10"));
        await _service.StopAsync();
        var devices = await new DeviceRegistry(_database.Factory).SearchAsync();
        Assert.Single(devices);
        Assert.Equal("10.0.0.10", devices[0].LastKnownIpAddress);
        Assert.Equal(Utc(1), devices[0].LastSeenAtUtc);
    }

    [Fact]
    public async Task Sweep_RefreshesLastSeen_ForOnlineDevices()
    {
        var id = Guid.NewGuid();
        _service.Observe(Observe(id, 0));
        await _service.StopAsync();
        _service = new DevicePersistenceService(_database.Factory, lastSeenWriteInterval: TimeSpan.FromMilliseconds(50));
        _service.Observe(Observe(id, 0));
        using var lifetime = new CancellationTokenSource();
        var sweep = _service.RunSweepAsync(
            () => new List<Device> { new(id, "swept device", IPAddress.Parse("10.0.0.5"), 50000) },
            lifetime.Token
        );
        await Task.Delay(250);
        lifetime.Cancel();
        try { await sweep; } catch (OperationCanceledException) { }
        await _service.StopAsync();
        var devices = await new DeviceRegistry(_database.Factory).SearchAsync();
        Assert.Single(devices);
        Assert.True(devices[0].LastSeenAtUtc >= Utc(4), $"Last seen {devices[0].LastSeenAtUtc:O} was not refreshed by the sweep.");
    }

    private static DeviceObservation Observe(Guid id, int seconds, string ip = "10.0.0.5") =>
        new(id, "swept device", ip, 50000, Utc(seconds));

    private static DateTime Utc(int seconds) => new(2026, 1, 1, 0, 0, seconds, DateTimeKind.Utc);
}

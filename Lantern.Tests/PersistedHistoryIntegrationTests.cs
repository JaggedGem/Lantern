using System.Net;
using Lantern.Application;
using Lantern.Configuration;
using Lantern.Data;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.Models;
using Lantern.Transfers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lantern.Tests;

/// <summary>End-to-end: real loopback transfers between two full application instances,
/// asserting the persisted SQLite history, device links and restart behavior.</summary>
public sealed class PersistedHistoryIntegrationTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lantern-persisted-" + Guid.NewGuid());

    private string SenderDirectory => Path.Combine(_root, "sender");
    private string ReceiverDirectory => Path.Combine(_root, "receiver");
    private string Destination => Path.Combine(_root, "received");

    private static LanternSettings Settings(string destination) => new()
    {
        DeviceName = "Test PC",
        TcpPort = 0,
        DiscoveryEnabled = false,
        DownloadDirectory = destination,
    };

    private static Task<Transfer> TerminalTask(TransferManager manager)
    {
        var completion = new TaskCompletionSource<Transfer>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.TransferChanged += (_, args) =>
        {
            if (args.Transfer.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Rejected or TransferStatus.Cancelled)
                completion.TrySetResult(args.Transfer);
        };
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task CompletedLoopbackTransfer_PersistsBothSidesWithFilesEventsAndDeviceLink()
    {
        Directory.CreateDirectory(Destination);
        var source = Path.Combine(_root, "payload.bin");
        var payload = new byte[150_000];
        new Random(7).NextBytes(payload);
        await File.WriteAllBytesAsync(source, payload);

        await using var sender = new LanternApplication(
            "Sender PC",
            identityPath: Path.Combine(SenderDirectory, "device-id.json"),
            settings: Settings(Destination)
        );
        await using var receiver = new LanternApplication(
            "Receiver PC",
            identityPath: Path.Combine(ReceiverDirectory, "device-id.json"),
            settings: Settings(Destination)
        );
        sender.Trust.TrustPeer(receiver.DeviceId, receiver.Fingerprint);
        receiver.Trust.TrustPeer(sender.DeviceId, sender.Fingerprint);
        receiver.Transfers.IncomingTransferRequested += (_, request) => request.Accept(Destination);
        await sender.StartAsync();
        await receiver.StartAsync();
        // Register each other as saved devices so transfer rows link to them.
        await sender.AddManualDeviceAsync(receiver.DeviceId, "Receiver PC", IPAddress.Loopback.ToString(), receiver.Transfers.ListeningPort!.Value);
        await receiver.AddManualDeviceAsync(sender.DeviceId, "Sender PC", IPAddress.Loopback.ToString(), sender.Transfers.ListeningPort!.Value);

        var files = await TransferSelection.FromPathsAsync([source], sender.Settings.ToTransferOptions());
        var outgoing = await sender.Transfers.SendAsync(
            new Device(receiver.DeviceId, "Receiver PC", IPAddress.Loopback, receiver.Transfers.ListeningPort.Value),
            files
        ).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TransferStatus.Completed, outgoing.Status);
        // Flush queued persistence observations.
        await sender.StopAsync();
        await receiver.StopAsync();

        var senderFactory = new LanternDbContextFactory(Path.Combine(SenderDirectory, "lantern.db"));
        await using (var context = await senderFactory.CreateDbContextAsync())
        {
            var row = await context.Transfers.Include(candidate => candidate.Files).Include(candidate => candidate.Events).SingleAsync();
            Assert.Equal(TransferRecordStatus.Completed, row.Status);
            Assert.Equal(TransferRecordDirection.Outgoing, row.Direction);
            Assert.Equal(receiver.DeviceId, row.RemoteDeviceId);
            Assert.Equal("Receiver PC", row.RemoteDeviceName);
            Assert.Equal(payload.Length, row.TransferredBytes);
            Assert.NotNull(row.StartedAtUtc);
            Assert.NotNull(row.CompletedAtUtc);
            var file = Assert.Single(row.Files);
            Assert.Equal("payload.bin", file.FileName);
            Assert.Equal(payload.Length, file.FileSize);
            Assert.Equal(TransferRecordFileStatus.Completed, file.Status);
            Assert.Equal(64, file.FileHash!.Length);
            Assert.Equal(source, file.LocalPath);
            var eventTypes = row.Events.Select(candidate => candidate.EventType).ToList();
            Assert.Contains(TransferEventType.TransferCreated, eventTypes);
            Assert.Contains(TransferEventType.TransferStarted, eventTypes);
            Assert.Contains(TransferEventType.TransferCompleted, eventTypes);
        }

        var receiverFactory = new LanternDbContextFactory(Path.Combine(ReceiverDirectory, "lantern.db"));
        await using (var context = await receiverFactory.CreateDbContextAsync())
        {
            var row = await context.Transfers.Include(candidate => candidate.Files).SingleAsync();
            Assert.Equal(TransferRecordDirection.Incoming, row.Direction);
            // The stored destination is the actual batch folder (…\received\Lantern-<id>).
            Assert.StartsWith(Destination, row.DestinationDirectory);
            var file = Assert.Single(row.Files);
            Assert.Equal(TransferRecordFileStatus.Completed, file.Status);
            Assert.NotNull(file.LocalPath);
            Assert.True(File.Exists(file.LocalPath));
        }

        // A saved device can be forgotten without losing its history.
        var registry = new DeviceRegistry(receiverFactory);
        Assert.True(await registry.ForgetAsync(sender.DeviceId));
        await using (var context = await receiverFactory.CreateDbContextAsync())
        {
            var row = await context.Transfers.Include(candidate => candidate.Files).SingleAsync();
            Assert.Null(row.RemoteDeviceId);
            Assert.Equal("Sender PC", row.RemoteDeviceName);
        }

        // Restart: a fresh instance on the same directory keeps the history and the identity,
        // and reports no transfers stuck in progress.
        var previousId = sender.DeviceId;
        await sender.DisposeAsync();
        await receiver.DisposeAsync();
        await using var restarted = new LanternApplication(
            "Sender PC",
            identityPath: Path.Combine(SenderDirectory, "device-id.json"),
            settings: Settings(Destination)
        );
        await restarted.StartAsync();
        Assert.Equal(previousId, restarted.DeviceId);
        var page = await restarted.PersistedHistory.SearchAsync(new TransferHistoryFilter());
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(TransferRecordStatus.Completed, page.Items[0].Status);
        Assert.Equal(0, await restarted.PersistedHistory.RecoverInterruptedAsync());
        await restarted.StopAsync();
    }

    [Fact]
    public async Task InterruptedIncomingRequest_IsRecoveredOnRestart()
    {
        Directory.CreateDirectory(SenderDirectory);
        await using var application = new LanternApplication(
            "Test PC",
            identityPath: Path.Combine(SenderDirectory, "device-id.json"),
            settings: Settings(SenderDirectory)
        );
        await application.StartAsync();
        var incoming = Transfer.CreateReceiving(
            Guid.NewGuid(),
            Guid.NewGuid(),
            application.DeviceId,
            [new TransferFile(Guid.NewGuid(), "half.bin", 500)],
            DateTimeOffset.UtcNow
        );
        var started = incoming.MarkWaitingForAcceptance().Start(DateTimeOffset.UtcNow);
        application.PersistedHistory.Observe(new TransferChangedEventArgs(started, started.Files[0].Id));
        await application.StopAsync();
        await application.DisposeAsync();

        // The next start must not leave the transfer marked in progress.
        await using var restarted = new LanternApplication(
            "Test PC",
            identityPath: Path.Combine(SenderDirectory, "device-id.json"),
            settings: Settings(SenderDirectory)
        );
        await restarted.StartAsync();
        var page = await restarted.PersistedHistory.SearchAsync(
            new TransferHistoryFilter(Status: TransferRecordStatus.Failed));
        var row = Assert.Single(page.Items);
        Assert.Equal(TransferRecordStatus.Failed, row.Status);
        var details = await restarted.PersistedHistory.GetDetailsAsync(row.Id);
        Assert.NotNull(details);
        Assert.Contains(details!.Events, candidate => candidate.EventType == TransferEventType.TransferInterrupted);
        await restarted.StopAsync();
    }
}

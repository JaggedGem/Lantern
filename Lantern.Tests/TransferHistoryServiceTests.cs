using System.Net;
using Lantern.Data;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.Models;
using Lantern.Transfers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lantern.Tests;

public sealed class TransferHistoryServiceTests : IAsyncLifetime
{
    private TestDatabase _database = null!;
    private TransferHistoryService _history = null!;

    public async Task InitializeAsync()
    {
        _database = TestDatabase.Create();
        await _database.InitializeAsync();
        _history = new TransferHistoryService(_database.Factory);
    }

    public async Task DisposeAsync() => await _history.DisposeAsync();

    private static readonly DateTimeOffset Base = new(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);

    private static TransferFile File(string name, long size) =>
        new(Guid.NewGuid(), name, size);

    private static Transfer Outgoing(params TransferFile[] files) =>
        Transfer.CreateSending(Guid.NewGuid(), Guid.NewGuid(), files, Base);

    /// <summary>An outgoing transfer taken to the Transferring state through the real state machine.</summary>
    private static Transfer StartedOutgoing(params TransferFile[] files)
    {
        var transfer = Outgoing(files).MarkConnecting().MarkWaitingForAcceptance().Start(Base);
        return transfer.ReportProgress(transfer.TotalBytes);
    }

    private static Transfer CompletedOutgoing(params TransferFile[] files) =>
        StartedOutgoing(files).Complete(Base);

    private static Transfer Incoming(Guid transferId, params TransferFile[] files) =>
        Transfer.CreateReceiving(transferId, Guid.NewGuid(), Guid.NewGuid(), files, Base);

    private async Task<TransferEntity> Row(Guid id)
    {
        await using var context = await _database.Factory.CreateDbContextAsync();
        return await context
            .Transfers
            .Include(candidate => candidate.Files)
            .Include(candidate => candidate.Events.OrderBy(candidate => candidate.Id))
            .SingleAsync(candidate => candidate.Id == id);
    }

    [Fact]
    public async Task OutgoingLifecycle_PersistsStatusesFilesAndVerificationResults()
    {
        var first = File("docs/report.txt", 100);
        var second = File("empty.txt", 0);
        var transfer = Outgoing(first, second);
        var peer = new Device(Guid.NewGuid(), "target", IPAddress.Loopback, 50000);
        _history.RecordOutgoingCreated(transfer, peer);
        _history.Observe(Observe(transfer, null));
        var waiting = transfer.MarkConnecting().MarkWaitingForAcceptance();
        _history.Observe(Observe(waiting, null));
        var started = waiting.Start(Base.AddSeconds(1));
        _history.Observe(Observe(started, first.Id));
        _history.Observe(Observe(started.ReportProgress(50), first.Id));
        var finished = started.ReportProgress(100).Complete(Base.AddSeconds(3));
        _history.Observe(new TransferChangedEventArgs(
            finished,
            second.Id,
            destinationDirectory: null,
            remoteEndPoint: null,
            fileResults:
            [
                new TransferFileResult(first.Id, "aaaa", @"C:\sources\report.txt"),
                new TransferFileResult(second.Id, "bbbb", @"C:\sources\empty.txt"),
            ]
        ));
        await _history.StopAsync();

        var row = await Row(transfer.Id);
        Assert.Equal(TransferRecordStatus.Completed, row.Status);
        Assert.Equal(TransferRecordDirection.Outgoing, row.Direction);
        Assert.Equal("target", row.RemoteDeviceName);
        Assert.Equal(100, row.TransferredBytes);
        Assert.Equal(Base.UtcDateTime.AddSeconds(1), row.StartedAtUtc);
        Assert.Equal(Base.UtcDateTime.AddSeconds(3), row.CompletedAtUtc);
        Assert.Equal(2, row.Files.Count);
        var storedFirst = row.Files.Single(candidate => candidate.FileName == "docs/report.txt");
        Assert.Equal(TransferRecordFileStatus.Completed, storedFirst.Status);
        Assert.Equal("aaaa", storedFirst.FileHash);
        Assert.Equal(@"C:\sources\report.txt", storedFirst.LocalPath);
        Assert.Equal(100, storedFirst.TransferredBytes);
        var eventTypes = row.Events.Select(candidate => candidate.EventType).ToArray();
        Assert.Contains(TransferEventType.TransferCreated, eventTypes);
        Assert.Contains(TransferEventType.TransferRequested, eventTypes);
        Assert.Contains(TransferEventType.TransferAccepted, eventTypes);
        Assert.Contains(TransferEventType.TransferStarted, eventTypes);
        Assert.Contains(TransferEventType.FileStarted, eventTypes);
        Assert.Contains(TransferEventType.FileCompleted, eventTypes);
        Assert.Contains(TransferEventType.TransferCompleted, eventTypes);
    }

    [Fact]
    public async Task IncomingRejectedLifecycle_RecordsRequestRejectionAndEndpoint()
    {
        var file = File("photo.jpg", 2048);
        var transfer = Incoming(Guid.NewGuid(), file);
        _history.RecordIncomingRequested(transfer, "192.168.1.44:51234");
        _history.Observe(Observe(transfer.MarkWaitingForAcceptance(), null));
        _history.Observe(Observe(transfer.MarkWaitingForAcceptance().Reject(Base.AddSeconds(5)), null));
        await _history.StopAsync();

        var row = await Row(transfer.Id);
        Assert.Equal(TransferRecordStatus.Rejected, row.Status);
        Assert.Equal(TransferRecordDirection.Incoming, row.Direction);
        Assert.Equal("192.168.1.44", row.RemoteDeviceIp);
        Assert.Equal(2048, row.TotalBytes);
        Assert.Equal(TransferRecordFileStatus.Pending, Assert.Single(row.Files).Status);
        var eventTypes = row.Events.Select(candidate => candidate.EventType).ToArray();
        Assert.Contains(TransferEventType.TransferCreated, eventTypes);
        Assert.Contains(TransferEventType.TransferRequested, eventTypes);
        Assert.Contains(TransferEventType.TransferRejected, eventTypes);
    }

    [Fact]
    public async Task FailedTransfer_RecordsErrorAndFailsUnfinishedFiles()
    {
        var file = File("big.bin", 1000);
        var transfer = Outgoing(file);
        var started = transfer.MarkConnecting().MarkWaitingForAcceptance().Start(Base);
        _history.Observe(Observe(transfer, null));
        _history.Observe(Observe(started, file.Id));
        _history.Observe(Observe(started.ReportProgress(400), file.Id));
        _history.Observe(Observe(
            started.ReportProgress(400).Fail(
                new TransferError(TransferFailureKind.Connection, "The connection was lost."),
                Base.AddSeconds(2)
            ),
            file.Id
        ));
        await _history.StopAsync();

        var row = await Row(transfer.Id);
        Assert.Equal(TransferRecordStatus.Failed, row.Status);
        Assert.Equal(400, row.TransferredBytes);
        Assert.Equal("The connection was lost.", row.ErrorMessage);
        Assert.Equal(TransferRecordFileStatus.Failed, Assert.Single(row.Files).Status);
        Assert.Contains(row.Events, candidate => candidate.EventType == TransferEventType.TransferFailed);
        // Failed transfers still record when they ended, so analytics can compute durations.
        Assert.Equal(Base.UtcDateTime.AddSeconds(2), row.CompletedAtUtc);
    }

    [Fact]
    public async Task CancelledTransfer_IsRecordedAsCancelled()
    {
        var file = File("video.mp4", 10_000);
        var transfer = Outgoing(file);
        var started = transfer.MarkConnecting().MarkWaitingForAcceptance().Start(Base);
        _history.Observe(Observe(transfer, null));
        _history.Observe(Observe(started, file.Id));
        _history.Observe(Observe(started.ReportProgress(2_000).Cancel(Base.AddSeconds(1)), file.Id));
        await _history.StopAsync();

        var row = await Row(transfer.Id);
        Assert.Equal(TransferRecordStatus.Cancelled, row.Status);
        Assert.Equal(2_000, row.TransferredBytes);
        Assert.Contains(row.Events, candidate => candidate.EventType == TransferEventType.TransferCancelled);
    }

    [Fact]
    public async Task TerminalObservations_DoNotResurrectDeletedRecords()
    {
        var transfer = CompletedOutgoing(File("x.bin", 10));
        _history.Observe(Observe(transfer, null));
        await _history.StopAsync();
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            await context.Transfers.ExecuteDeleteAsync();
        }
        _history.Observe(Observe(transfer, null));
        await _history.StopAsync();
        await using var verify = await _database.Factory.CreateDbContextAsync();
        Assert.Empty(await verify.Transfers.ToListAsync());
    }

    [Fact]
    public async Task Recovery_MarksInterruptedTransfersFailedWithEvent()
    {
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            var interrupted = new TransferEntity
            {
                Id = Guid.NewGuid(),
                RemoteDeviceName = "peer",
                Direction = TransferRecordDirection.Incoming,
                Status = TransferRecordStatus.InProgress,
                CreatedAtUtc = Base.UtcDateTime,
                StartedAtUtc = Base.UtcDateTime,
                TotalBytes = 500,
                TransferredBytes = 250,
                Files =
                [
                    new TransferFileEntity
                    {
                        FileName = "half.bin",
                        FileSize = 500,
                        TransferredBytes = 250,
                        Status = TransferRecordFileStatus.InProgress,
                    },
                ],
            };
            context.Transfers.Add(interrupted);
            context.Transfers.Add(new TransferEntity
            {
                Id = Guid.NewGuid(),
                RemoteDeviceName = "peer",
                Direction = TransferRecordDirection.Outgoing,
                Status = TransferRecordStatus.Pending,
                CreatedAtUtc = Base.UtcDateTime,
                TotalBytes = 10,
            });
            await context.SaveChangesAsync();
        }
        var recovered = await _history.RecoverInterruptedAsync();
        Assert.Equal(2, recovered);
        await using var verify = await _database.Factory.CreateDbContextAsync();
        var rows = await verify.Transfers.Include(candidate => candidate.Events).ToListAsync();
        Assert.All(rows, row =>
        {
            Assert.Equal(TransferRecordStatus.Failed, row.Status);
            Assert.NotNull(row.CompletedAtUtc);
            Assert.Contains(row.Events, candidate => candidate.EventType == TransferEventType.TransferInterrupted);
        });
        var files = rows.SelectMany(row => row.Files).ToList();
        Assert.All(files, file => Assert.Equal(TransferRecordFileStatus.Failed, file.Status));
    }

    [Fact]
    public async Task RetrySource_RequiresFailedOutgoingTransferWithExistingPaths()
    {
        var failedId = Guid.NewGuid();
        var linkedDevice = Guid.NewGuid();
        await new DeviceRegistry(_database.Factory).UpsertObservationAsync(
            linkedDevice,
            "retry peer",
            "10.2.0.1",
            1,
            Base.UtcDateTime
        );
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            context.Transfers.Add(new TransferEntity
            {
                Id = failedId,
                RemoteDeviceId = linkedDevice,
                RemoteDeviceName = "retry peer",
                Direction = TransferRecordDirection.Outgoing,
                Status = TransferRecordStatus.Failed,
                CreatedAtUtc = Base.UtcDateTime,
                TotalBytes = 300,
                Files =
                [
                    new TransferFileEntity
                    {
                        FileName = "a.txt",
                        FileSize = 300,
                        LocalPath = @"C:\data\a.txt",
                        Status = TransferRecordFileStatus.Failed,
                    },
                ],
            });
            await context.SaveChangesAsync();
        }
        var source = await _history.GetRetrySourceAsync(failedId);
        Assert.NotNull(source);
        Assert.Equal("retry peer", source!.RemoteDeviceName);
        Assert.Equal(@"C:\data\a.txt", Assert.Single(source.Files).LocalPath);
        Assert.Null(await _history.GetRetrySourceAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Search_SupportsFiltersSortingAndPaging()
    {
        var deviceA = Guid.NewGuid();
        await new DeviceRegistry(_database.Factory).UpsertObservationAsync(
            deviceA,
            "alpha",
            "10.1.1.9",
            1,
            Base.UtcDateTime
        );
        await using (var context = await _database.Factory.CreateDbContextAsync())
        {
            for (var index = 0; index < 5; index++)
            {
                var transfer = new TransferEntity
                {
                    Id = Guid.NewGuid(),
                    RemoteDeviceId = deviceA,
                    RemoteDeviceName = index % 2 == 0 ? "alpha" : "beta",
                    RemoteDeviceIp = "10.1.1." + index,
                    Direction = index % 2 == 0 ? TransferRecordDirection.Incoming : TransferRecordDirection.Outgoing,
                    Status = index < 3 ? TransferRecordStatus.Completed : TransferRecordStatus.Failed,
                    CreatedAtUtc = Base.UtcDateTime.AddDays(index),
                    TotalBytes = 100 * (index + 1),
                    TransferredBytes = index < 3 ? 100 * (index + 1) : 10,
                };
                transfer.Files.Add(new TransferFileEntity
                {
                    FileName = $"report-{index}.pdf",
                    FileSize = 100 * (index + 1),
                    Status = TransferRecordFileStatus.Completed,
                });
                context.Transfers.Add(transfer);
            }
            await context.SaveChangesAsync();
        }
        Assert.Equal(5, (await _history.SearchAsync(new TransferHistoryFilter(Take: 100))).TotalCount);
        Assert.Equal(3, (await _history.SearchAsync(new TransferHistoryFilter(Search: "alpha"))).TotalCount);
        Assert.Single((await _history.SearchAsync(new TransferHistoryFilter(Search: "report-3.pdf"))).Items);
        Assert.Equal(3, (await _history.SearchAsync(new TransferHistoryFilter(Status: TransferRecordStatus.Completed))).TotalCount);
        Assert.Equal(3, (await _history.SearchAsync(new TransferHistoryFilter(Direction: TransferRecordDirection.Incoming))).TotalCount);
        var range = await _history.SearchAsync(new TransferHistoryFilter(
            FromUtc: Base.UtcDateTime.AddDays(1),
            ToUtc: Base.UtcDateTime.AddDays(3)
        ));
        Assert.Equal(2, range.TotalCount);
        var largest = await _history.SearchAsync(new TransferHistoryFilter(Sort: TransferHistorySort.LargestFirst, Take: 2));
        Assert.Equal(500, largest.Items[0].TotalBytes);
        var secondPage = await _history.SearchAsync(new TransferHistoryFilter(Skip: 3, Take: 100));
        Assert.Equal(2, secondPage.Items.Count);
    }

    [Fact]
    public async Task DeleteAndClear_RemoveHistoryWithoutSideEffects()
    {
        var transfer = CompletedOutgoing(File("x.bin", 10));
        _history.Observe(Observe(transfer, null));
        await _history.StopAsync();
        Assert.True(await _history.DeleteAsync(transfer.Id));
        Assert.False(await _history.DeleteAsync(transfer.Id));
        var other = CompletedOutgoing(File("y.bin", 10));
        _history = new TransferHistoryService(_database.Factory);
        _history.Observe(Observe(other, null));
        await _history.StopAsync();
        Assert.Equal(1, await _history.ClearAsync());
        Assert.Equal(0, await _history.ClearAsync());
    }

    private static TransferChangedEventArgs Observe(Transfer transfer, Guid? currentFileId) => new(transfer, currentFileId);
}

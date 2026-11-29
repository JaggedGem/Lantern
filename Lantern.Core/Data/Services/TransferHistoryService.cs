using System.IO;
using System.Threading.Channels;
using Lantern.Data.Entities;
using Lantern.Models;
using Lantern.Transfers;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data.Services;

/// <summary>
/// Persists the actual transfer lifecycle into SQLite: one row per transfer, per file
/// and a timeline of events. All recording work happens on a single background consumer;
/// networking event threads only enqueue immutable snapshots. Queries run directly on the
/// database for the history and reporting UI.
/// </summary>
public sealed partial class TransferHistoryService : IAsyncDisposable
{
    private readonly IDbContextFactory<LanternDbContext> _factory;
    private readonly DeviceRegistry _registry;
    private readonly Func<Guid, Device?>? _liveDeviceLookup;
    private readonly Channel<WorkItem> _queue;
    private readonly Task _consumer;
    private readonly object _liveSync = new();
    private readonly Dictionary<Guid, LiveState> _live = new();
    private volatile bool _disposed;

    public TransferHistoryService(
        IDbContextFactory<LanternDbContext> factory,
        Func<Guid, Device?>? liveDeviceLookup = null
    )
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _liveDeviceLookup = liveDeviceLookup;
        _registry = new DeviceRegistry(factory);
        _queue = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = true });
        _consumer = ConsumeAsync(_queue.Reader);
    }

    /// <summary>Records an outgoing transfer at creation time, before the request is sent.
    /// The record is created by the background consumer in queue order, so it cannot race
    /// with live-transfer updates.</summary>
    public void RecordOutgoingCreated(Transfer transfer, Device? peer, Guid? retryOfTransferId = null)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        _queue.Writer.TryWrite(
            new CreationObservation(
                transfer,
                TransferRecordDirection.Outgoing,
                Peer: peer,
                RemoteEndPoint: null,
                RetryOfTransferId: retryOfTransferId
            )
        );
    }

    /// <summary>Records an incoming transfer when its request arrives; no bytes are stored.</summary>
    public void RecordIncomingRequested(Transfer transfer, string? remoteEndPoint)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        _queue.Writer.TryWrite(
            new CreationObservation(
                transfer,
                TransferRecordDirection.Incoming,
                Peer: null,
                RemoteEndPoint: remoteEndPoint,
                RetryOfTransferId: null
            )
        );
    }

    /// <summary>Queue a live transfer-state observation. Safe to call from background event threads.</summary>
    public void Observe(TransferChangedEventArgs args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(args);
        _queue.Writer.TryWrite(
            new TransferObservation(
                args.Transfer,
                args.CurrentFileId,
                args.DestinationDirectory,
                args.RemoteEndPoint,
                args.FileResults
            )
        );
    }

    /// <summary>Marks transfers that were non-terminal in the database as failed after a restart.</summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken token = default)
    {
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var stuck = await context
            .Transfers
            .Where(transfer =>
                transfer.Status == TransferRecordStatus.Pending
                || transfer.Status == TransferRecordStatus.Accepted
                || transfer.Status == TransferRecordStatus.InProgress
            )
            .ToListAsync(token)
            .ConfigureAwait(false);
        if (stuck.Count == 0) return 0;
        var now = DateTime.UtcNow;
        foreach (var transfer in stuck)
        {
            transfer.Status = TransferRecordStatus.Failed;
            transfer.ErrorMessage = "Interrupted: Lantern closed or restarted during the transfer.";
            transfer.CompletedAtUtc = now;
            foreach (var file in transfer.Files.Where(file =>
                         file.Status is TransferRecordFileStatus.Pending or TransferRecordFileStatus.InProgress
                     ))
                file.Status = TransferRecordFileStatus.Failed;
            transfer.Events.Add(new TransferEventEntity
            {
                EventType = TransferEventType.TransferInterrupted,
                OccurredAtUtc = now,
                Description = "The application closed before this transfer finished.",
            });
        }
        await context.SaveChangesAsync(token).ConfigureAwait(false);
        return stuck.Count;
    }

    private async Task RecordCreatedAsync(
        Transfer transfer,
        TransferRecordDirection direction,
        string peerName,
        string? peerIp,
        string? remoteEndPoint,
        Guid? retryOfTransferId,
        CancellationToken token = default
    )
    {
        peerName = Truncate(peerName, 128);
        var createdAt = transfer.CreatedAt.UtcDateTime;
        await using var context = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
        var remoteDeviceId = await ResolveLinkedDeviceIdAsync(
            direction == TransferRecordDirection.Outgoing ? transfer.DestinationDeviceId : transfer.SourceDeviceId,
            token
        ).ConfigureAwait(false);
        context.Transfers.Add(
            new TransferEntity
            {
                Id = transfer.Id,
                RemoteDeviceId = remoteDeviceId,
                RemoteDeviceName = peerName,
                RemoteDeviceIp = peerIp ?? remoteEndPoint,
                Direction = direction,
                Status = TransferRecordStatus.Pending,
                RetryOfTransferId = retryOfTransferId,
                CreatedAtUtc = createdAt,
                TotalBytes = transfer.TotalBytes,
                TransferredBytes = 0,
                Files = transfer
                    .Files.Select(file => new TransferFileEntity
                    {
                        FileName = file.RelativePath,
                        FileSize = file.SizeBytes,
                        Status = TransferRecordFileStatus.Pending,
                    })
                    .ToList(),
                Events =
                [
                    new TransferEventEntity
                    {
                        EventType = TransferEventType.TransferCreated,
                        OccurredAtUtc = createdAt,
                        Description = direction == TransferRecordDirection.Outgoing
                            ? $"Prepared {transfer.Files.Count} file(s) ({ModelsSize(transfer.TotalBytes)}) for {peerName}."
                            : $"Requested by {peerName} ({ModelsSize(transfer.TotalBytes)}).",
                    },
                    ..(direction == TransferRecordDirection.Incoming
                        ? new[]
                        {
                            new TransferEventEntity
                            {
                                EventType = TransferEventType.TransferRequested,
                                OccurredAtUtc = createdAt,
                                Description = "An approval decision is required.",
                            },
                        }
                        : Array.Empty<TransferEventEntity>()),
                ],
            }
        );
        await context.SaveChangesAsync(token).ConfigureAwait(false);
        lock (_live)
            _live[transfer.Id] = new LiveState(transfer.Status, null, transfer.TransferredBytes, createdAt);
    }

    private async Task ConsumeAsync(ChannelReader<WorkItem> reader)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    switch (item)
                    {
                        case CreationObservation creation:
                            await ApplyCreationAsync(creation).ConfigureAwait(false);
                            break;
                        case TransferObservation observation:
                            await ApplyObservationAsync(observation).ConfigureAwait(false);
                            break;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceError($"Transfer history: {error}");
                }
            }
        }
        catch (ChannelClosedException) { }
    }

    private async Task ApplyCreationAsync(CreationObservation creation)
    {
        var transfer = creation.Snapshot;
        lock (_live)
        {
            if (_live.ContainsKey(transfer.Id))
                return; // Already recorded; the observation path owns further updates.
        }
        var peerId = creation.Direction == TransferRecordDirection.Outgoing
            ? transfer.DestinationDeviceId
            : transfer.SourceDeviceId;
        var peer = creation.Peer ?? _liveDeviceLookup?.Invoke(peerId);
        var name = peer?.Name ?? await ResolvePeerNameAsync(peerId).ConfigureAwait(false);
        var ip = peer?.IpAddress.ToString() ?? ParseEndPointAddress(creation.RemoteEndPoint);
        await RecordCreatedAsync(
            transfer,
            creation.Direction,
            name,
            ip,
            creation.RemoteEndPoint,
            creation.RetryOfTransferId
        ).ConfigureAwait(false);
    }

    private async Task ApplyObservationAsync(TransferObservation observation)
    {
        var transfer = observation.Snapshot;
        bool firstObservation;
        lock (_live)
            firstObservation = !_live.ContainsKey(transfer.Id);
        if (firstObservation)
        {
            // A transfer observed before its explicit creation (or after a restart of the
            // coordinator): create the record first, then continue with the update.
            var peerId = transfer.Direction == TransferDirection.Sending
                ? transfer.DestinationDeviceId
                : transfer.SourceDeviceId;
        await ApplyCreationAsync(
                new CreationObservation(
                    transfer,
                    transfer.Direction == TransferDirection.Sending
                        ? TransferRecordDirection.Outgoing
                        : TransferRecordDirection.Incoming,
                    Peer: null,
                    RemoteEndPoint: observation.RemoteEndPoint,
                    RetryOfTransferId: transfer.RetryOfTransferId
                )
            ).ConfigureAwait(false);
        }
        LiveState previous;
        lock (_live)
        {
            if (!_live.TryGetValue(transfer.Id, out previous!))
                return;
        }
        if (transfer.Status == previous.Status && observation.Snapshot.TransferredBytes == previous.KnownTransferredBytes)
            return;

        var modelStatus = transfer.Status;
        var now = DateTime.UtcNow;
        var events = new List<TransferEventEntity>();
        string? errorMessage = null;
        TransferRecordStatus recordStatus;

        if (modelStatus != previous.Status)
        {
            switch (modelStatus)
            {
                case TransferStatus.Connecting:
                    recordStatus = TransferRecordStatus.Pending;
                    break;
                case TransferStatus.WaitingForAcceptance:
                    recordStatus = TransferRecordStatus.Pending;
                    if (transfer.Direction == TransferDirection.Sending)
                        events.Add(
                            new TransferEventEntity
                            {
                                EventType = TransferEventType.TransferRequested,
                                OccurredAtUtc = now,
                                Description = "Waiting for the recipient's decision.",
                            }
                        );
                    break;
                case TransferStatus.Transferring:
                    recordStatus = TransferRecordStatus.InProgress;
                    if (previous.Status is TransferStatus.Pending or TransferStatus.Connecting or TransferStatus.WaitingForAcceptance)
                    {
                        events.Add(
                            new TransferEventEntity
                            {
                                EventType = TransferEventType.TransferAccepted,
                                OccurredAtUtc = now,
                                Description = "The recipient accepted the transfer.",
                            }
                        );
                    }
                    events.Add(
                        new TransferEventEntity
                        {
                            EventType = TransferEventType.TransferStarted,
                            OccurredAtUtc = now,
                        }
                    );
                    break;
                case TransferStatus.Completed:
                    recordStatus = TransferRecordStatus.Completed;
                    events.Add(
                        new TransferEventEntity
                        {
                            EventType = TransferEventType.TransferCompleted,
                            OccurredAtUtc = now,
                            Description = "All files were transferred and verified.",
                        }
                    );
                    break;
                case TransferStatus.Failed:
                    recordStatus = TransferRecordStatus.Failed;
                    errorMessage = Truncate(transfer.Error?.Description ?? "The transfer failed.", 1024);
                    events.Add(
                        new TransferEventEntity
                        {
                            EventType = TransferEventType.TransferFailed,
                            OccurredAtUtc = now,
                            Description = errorMessage,
                        }
                    );
                    break;
                case TransferStatus.Cancelled:
                    recordStatus = TransferRecordStatus.Cancelled;
                    events.Add(
                        new TransferEventEntity
                        {
                            EventType = TransferEventType.TransferCancelled,
                            OccurredAtUtc = now,
                        }
                    );
                    break;
                case TransferStatus.Rejected:
                    recordStatus = TransferRecordStatus.Rejected;
                    events.Add(
                        new TransferEventEntity
                        {
                            EventType = TransferEventType.TransferRejected,
                            OccurredAtUtc = now,
                            Description = "The recipient declined the transfer.",
                        }
                    );
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported transfer status '{modelStatus}'.");
            }
        }
        else
        {
            recordStatus = MapStatus(modelStatus);
        }

        // File-level transitions derived from the currently transferring file.
        var currentFileId = observation.CurrentFileId;
        Guid? completedFileId = null;
        Guid? startedFileId = null;
        if (currentFileId != previous.CurrentFileId)
        {
            if (previous.CurrentFileId is { } previousFile)
            {
                completedFileId = previousFile;
                events.Add(
                    new TransferEventEntity
                    {
                        EventType = TransferEventType.FileCompleted,
                        OccurredAtUtc = now,
                        Description = $"File {previousFile:D} finished.",
                    }
                );
            }
            if (currentFileId is { } nextFile && modelStatus is TransferStatus.Transferring)
            {
                startedFileId = nextFile;
                events.Add(
                    new TransferEventEntity
                    {
                        EventType = TransferEventType.FileStarted,
                        OccurredAtUtc = now,
                        Description = $"File {nextFile:D} started.",
                    }
                );
            }
        }

        // Progress writes are throttled; status changes and terminal states always write.
        var throttle = modelStatus == previous.Status
            && recordStatus == TransferRecordStatus.InProgress
            && now - previous.LastWriteAtUtc < ProgressWriteInterval;
        if (events.Count == 0 && throttle)
        {
            lock (_live)
                _live[transfer.Id] = previous with { KnownTransferredBytes = transfer.TransferredBytes };
            return;
        }

        await using var context = await _factory.CreateDbContextAsync().ConfigureAwait(false);
        var row = await context
            .Transfers
            .Include(candidate => candidate.Files)
            .FirstOrDefaultAsync(candidate => candidate.Id == transfer.Id)
            .ConfigureAwait(false);
        if (row is null)
            return; // The record was deleted while the transfer was running; do not resurrect it.
        if (IsTerminal(recordStatus) && IsTerminal(row.Status))
            return; // Already finalized (e.g. startup recovery).

        row.Status = recordStatus;
        if (recordStatus == TransferRecordStatus.InProgress && row.StartedAtUtc is null)
            row.StartedAtUtc = transfer.StartedAt?.UtcDateTime ?? now;
        // Bytes are monotonic; throttle windows can skip intermediate writes, so the row
        // always catches up to the newest observed count.
        if (transfer.TransferredBytes > row.TransferredBytes)
            row.TransferredBytes = transfer.TransferredBytes;
        if (errorMessage != null)
            row.ErrorMessage = errorMessage;
        if (observation.DestinationDirectory is { } directory)
            row.DestinationDirectory = Truncate(directory, 1024);

        if (completedFileId is { } finished)
        {
            var file = row.Files.FirstOrDefault(candidate => candidate.FileName == FindRelativePath(transfer, finished));
            if (file != null && file.Status != TransferRecordFileStatus.Completed)
            {
                file.Status = TransferRecordFileStatus.Completed;
                file.TransferredBytes = file.FileSize;
            }
        }
        if (startedFileId is { } started)
        {
            var file = row.Files.FirstOrDefault(candidate => candidate.FileName == FindRelativePath(transfer, started));
            if (file != null && file.Status == TransferRecordFileStatus.Pending)
                file.Status = TransferRecordFileStatus.InProgress;
        }

        // Terminal states finalize every file row and apply verification results.
        if (IsTerminal(recordStatus))
        {
            row.CompletedAtUtc = transfer.FinishedAt?.UtcDateTime ?? now;
            var resultsById = (observation.FileResults ?? Array.Empty<TransferFileResult>())
                .GroupBy(result => result.FileId)
                .ToDictionary(group => group.Key, group => group.Last());
            foreach (var file in row.Files)
            {
                var model = transfer.Files.FirstOrDefault(candidate => candidate.RelativePath == file.FileName);
                if (model != null && resultsById.TryGetValue(model.Id, out var result))
                {
                    file.FileHash = result.Sha256;
                    file.LocalPath = result.LocalPath is { } localPath ? Truncate(localPath, 1024) : null;
                    file.Status = TransferRecordFileStatus.Completed;
                    file.TransferredBytes = file.FileSize;
                }
                else if (file.Status is TransferRecordFileStatus.Pending or TransferRecordFileStatus.InProgress
                         && recordStatus is not TransferRecordStatus.Rejected)
                {
                    file.Status = TransferRecordFileStatus.Failed;
                }
            }
            if (resultsById.Count > 0)
            {
                var verified = resultsById.Values.Count(result => result.Sha256.Length == 64);
                events.Add(
                    new TransferEventEntity
                    {
                        EventType = TransferEventType.FileCompleted,
                        OccurredAtUtc = row.CompletedAtUtc.Value,
                        Description = $"{verified} file(s) verified with SHA-256.",
                    }
                );
            }
        }

        foreach (var entry in events)
            row.Events.Add(entry);
        await context.SaveChangesAsync().ConfigureAwait(false);
        lock (_live)
            _live[transfer.Id] = new LiveState(modelStatus, currentFileId, transfer.TransferredBytes, now);
    }

    private async Task<string> ResolvePeerNameAsync(Guid peerId, CancellationToken token = default)
    {
        var live = _liveDeviceLookup?.Invoke(peerId);
        if (live != null && !string.IsNullOrWhiteSpace(live.Name))
            return live.Name;
        var saved = await _registry.FindAsync(peerId, token).ConfigureAwait(false);
        return saved?.DisplayName ?? peerId.ToString("D");
    }

    private async Task<Guid?> ResolveLinkedDeviceIdAsync(Guid peerId, CancellationToken token)
    {
        var saved = await _registry.FindAsync(peerId, token).ConfigureAwait(false);
        return saved?.Id;
    }

    private static string? ParseEndPointAddress(string? remoteEndPoint)
    {
        if (string.IsNullOrWhiteSpace(remoteEndPoint)) return null;
        var index = remoteEndPoint.LastIndexOf(':');
        return index > 0 ? remoteEndPoint[..index].Trim('[', ']') : remoteEndPoint;
    }

    private static string? FindRelativePath(Transfer transfer, Guid fileId) =>
        transfer.Files.FirstOrDefault(file => file.Id == fileId)?.RelativePath;

    internal static string ModelsSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    internal static TransferRecordStatus MapStatus(TransferStatus status) => status switch
    {
        TransferStatus.Pending or TransferStatus.Connecting or TransferStatus.WaitingForAcceptance =>
            TransferRecordStatus.Pending,
        TransferStatus.Transferring => TransferRecordStatus.InProgress,
        TransferStatus.Completed => TransferRecordStatus.Completed,
        TransferStatus.Failed => TransferRecordStatus.Failed,
        TransferStatus.Cancelled => TransferRecordStatus.Cancelled,
        TransferStatus.Rejected => TransferRecordStatus.Rejected,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    private static bool IsTerminal(TransferRecordStatus status) =>
        status
            is TransferRecordStatus.Completed
                or TransferRecordStatus.Failed
                or TransferRecordStatus.Cancelled
                or TransferRecordStatus.Rejected;

    private static string Truncate(string value, int maximum)
    {
        value = value.Trim();
        return value.Length <= maximum ? value : value[..maximum];
    }

    /// <summary>Drain queued observations and stop the consumer.</summary>
    public async Task StopAsync()
    {
        _queue.Writer.TryComplete();
        try
        {
            await _consumer.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError($"Transfer history: {error}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private sealed record LiveState(
        TransferStatus Status,
        Guid? CurrentFileId,
        long KnownTransferredBytes,
        DateTime LastWriteAtUtc
    )
    {
        public LiveState(TransferStatus status, Guid? currentFileId, long knownTransferredBytes)
            : this(status, currentFileId, knownTransferredBytes, DateTime.UtcNow) { }
    }

    private sealed record TransferObservation(
        Transfer Snapshot,
        Guid? CurrentFileId,
        string? DestinationDirectory,
        string? RemoteEndPoint,
        IReadOnlyList<TransferFileResult>? FileResults
    ) : WorkItem;

    private sealed record CreationObservation(
        Transfer Snapshot,
        TransferRecordDirection Direction,
        Device? Peer,
        string? RemoteEndPoint,
        Guid? RetryOfTransferId
    ) : WorkItem;

    private abstract record WorkItem;

    public static readonly TimeSpan ProgressWriteInterval = TimeSpan.FromSeconds(1);
}

using System.Threading.Channels;
using Lantern.Models;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Data.Services;

/// <summary>One detached device observation destined for the registry.</summary>
public sealed record DeviceObservation(
    Guid Id,
    string AdvertisedName,
    string IpAddress,
    int Port,
    DateTime ObservedAtUtc,
    bool ManuallyAdded = false
);

/// <summary>
/// Synchronizes live discovery observations with the persistent registry.
/// Discovery events arrive on background threads; this coordinator queues them and
/// performs all database work on a single consumer task. Heartbeat-driven last-seen
/// updates are throttled so no record is written per heartbeat.
/// </summary>
public sealed class DevicePersistenceService : IAsyncDisposable
{
    private readonly IDbContextFactory<LanternDbContext> _factory;
    private readonly Channel<DeviceObservation> _queue;
    private readonly Dictionary<Guid, PersistedObservation> _persisted = new();
    private readonly Dictionary<Guid, DeviceObservation> _pending = new();
    private readonly DeviceRegistry _registry;
    private readonly Task _consumer;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lastSeenWriteInterval;
    private bool _disposed;

    public DevicePersistenceService(
        IDbContextFactory<LanternDbContext> factory,
        TimeSpan? lastSeenWriteInterval = null,
        TimeProvider? clock = null
    )
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _clock = clock ?? TimeProvider.System;
        _lastSeenWriteInterval = lastSeenWriteInterval ?? DefaultLastSeenWriteInterval;
        _registry = new DeviceRegistry(factory);
        _queue = Channel.CreateUnbounded<DeviceObservation>(new UnboundedChannelOptions { SingleReader = true });
        _consumer = ConsumeAsync(_queue.Reader);
    }

    public static readonly TimeSpan DefaultLastSeenWriteInterval = TimeSpan.FromMinutes(1);

    public DeviceRegistry Registry => _registry;

    /// <summary>Queue an observation; never blocks the (possibly background) event thread.</summary>
    public void Observe(DeviceObservation observation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(observation);
        _queue.Writer.TryWrite(observation);
    }

    public void Observe(Device device, bool manuallyAdded = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        Observe(new DeviceObservation(
            device.Id,
            device.Name,
            device.IpAddress.ToString(),
            device.Port,
            device.LastSeen.UtcDateTime,
            manuallyAdded
        ));
    }

    /// <summary>Persist a full discovery sweep; throttled to meaningful last-seen changes.</summary>
    public void ObserveAll(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        foreach (var device in devices)
            Observe(device);
    }

    /// <summary>Periodically enqueues the live discovery snapshot so last-seen timestamps
    /// advance for continuously online devices without writing per heartbeat.</summary>
    public async Task RunSweepAsync(Func<IReadOnlyList<Device>> snapshot, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        try
        {
            using var timer = new PeriodicTimer(_lastSeenWriteInterval, _clock);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                ObserveAll(snapshot());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task ConsumeAsync(ChannelReader<DeviceObservation> reader)
    {
        try
        {
            await foreach (var observation in reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await ApplyAsync(observation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // A failed observation must not stop the consumer; subsequent observations retry.
                    ReportError(error);
                }
            }
        }
        catch (ChannelClosedException) { }
    }

    private async Task ApplyAsync(DeviceObservation observation)
    {
        bool skipped;
        lock (_persisted)
        {
            if (_persisted.TryGetValue(observation.Id, out var known))
            {
                var metadataChanged =
                    known.AdvertisedName != observation.AdvertisedName
                    || known.IpAddress != observation.IpAddress
                    || known.Port != observation.Port
                    || known.ManuallyAdded != observation.ManuallyAdded;
                var lastSeenProgressed = observation.ObservedAtUtc - known.LastSeenAtUtc >= _lastSeenWriteInterval;
                if (!metadataChanged && !lastSeenProgressed)
                {
                    // Keep the newest heartbeat so shutdown can flush an accurate last-seen.
                    skipped = true;
                }
                else skipped = false;
            }
            else skipped = false;
        }
        if (skipped)
        {
            lock (_pending)
            {
                if (!_pending.TryGetValue(observation.Id, out var existing)
                    || observation.ObservedAtUtc > existing.ObservedAtUtc)
                    _pending[observation.Id] = observation;
            }
            return;
        }
        var created = await _registry
            .UpsertObservationAsync(
                observation.Id,
                observation.AdvertisedName,
                observation.IpAddress,
                observation.Port,
                observation.ObservedAtUtc,
                observation.ManuallyAdded
            )
            .ConfigureAwait(false);
        lock (_persisted)
        {
            _persisted[observation.Id] = new PersistedObservation(
                observation.AdvertisedName,
                observation.IpAddress,
                observation.Port,
                observation.ObservedAtUtc,
                observation.ManuallyAdded
            );
            _pending.Remove(observation.Id);
        }
        _ = created;
    }

    /// <summary>Drain queued observations, flush pending throttled heartbeats, then stop.</summary>
    public async Task StopAsync()
    {
        _queue.Writer.TryComplete();
        var consumer = _consumer;
        try
        {
            await consumer.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ReportError(error);
        }
        await FlushPendingAsync().ConfigureAwait(false);
    }

    private async Task FlushPendingAsync()
    {
        DeviceObservation[] pending;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            pending = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var observation in pending)
        {
            try
            {
                await _registry
                    .UpsertObservationAsync(
                        observation.Id,
                        observation.AdvertisedName,
                        observation.IpAddress,
                        observation.Port,
                        observation.ObservedAtUtc,
                        observation.ManuallyAdded
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                ReportError(error);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private static void ReportError(Exception error)
    {
        System.Diagnostics.Trace.TraceError($"Device persistence: {error}");
    }

    private sealed record PersistedObservation(
        string AdvertisedName,
        string IpAddress,
        int Port,
        DateTime LastSeenAtUtc,
        bool ManuallyAdded
    );
}

using Lantern.Configuration;
using Lantern.Data;
using Lantern.Data.Services;
using Lantern.Diagnostics;
using Lantern.Models;
using Lantern.Networking.Discovery;
using Lantern.Security;
using Lantern.Transfers;
using Microsoft.EntityFrameworkCore;

namespace Lantern.Application;

/// <summary>Headless application composition with persisted preferences, trust, history and diagnostics.</summary>
public sealed class LanternApplication : IAsyncDisposable
{
    private readonly DiscoveryOptions _discoveryOptions;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly PeerIdentity _identity;
    private readonly FileStream _instanceLock;
    private readonly IDbContextFactory<LanternDbContext> _database;
    private readonly DevicePersistenceService _devicePersistence;
    private readonly TransferHistoryService _persistedHistory;
    private CancellationTokenSource? _sweepLifetime;
    private Task? _sweep;
    private DeviceDiscovery? _discovery;
    private bool _running;
    private bool _disposed;

    public static string DefaultDataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Lantern"
        );

    public static LanternApplication Open(string? dataDirectory = null, string? databasePath = null)
    {
        var directory = Path.GetFullPath(dataDirectory ?? DefaultDataDirectory);
        var settings = new SettingsStore(Path.Combine(directory, "settings.json")).Load();
        return new(
            settings.DeviceName,
            settings.TcpPort,
            identityPath: Path.Combine(directory, "device-id.json"),
            settings: settings,
            databasePath: databasePath
        );
    }

    public LanternApplication(
        string deviceName,
        int tcpPort = 0,
        TransferOptions? transferOptions = null,
        DiscoveryOptions? discoveryOptions = null,
        string? identityPath = null,
        LanternSettings? settings = null,
        string? databasePath = null
    )
    {
        Settings =
            settings
            ?? new LanternSettings
            {
                DeviceName = deviceName,
                TcpPort = tcpPort,
                MaximumConcurrentTransfers = transferOptions?.MaximumConcurrentTransfers ?? 2,
                MaximumFilesPerTransfer = transferOptions?.MaximumFilesPerTransfer ?? 1024,
                MaximumTransferBytes =
                    transferOptions?.MaximumTransferBytes ?? 100L * 1024 * 1024 * 1024,
                DecisionTimeout = transferOptions?.RequestTimeout ?? TimeSpan.FromMinutes(2),
                NetworkTimeout = transferOptions?.InactivityTimeout ?? TimeSpan.FromSeconds(30),
                Discovery = discoveryOptions ?? new(),
            };
        Settings.Validate();
        _discoveryOptions = discoveryOptions ?? Settings.Discovery;
        identityPath = Path.GetFullPath(
            identityPath ?? Path.Combine(DefaultDataDirectory, "device-id.json")
        );
        var directory = Path.GetDirectoryName(identityPath)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
        }
        // The stable database location is %LOCALAPPDATA%\Lantern\lantern.db. Custom data
        // directories (tests, portable setups) keep the database beside their settings.
        databasePath ??= directory == Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Lantern"))
            ? LanternDbContextFactory.DefaultDatabasePath
            : Path.Combine(directory, "lantern.db");
        DatabaseLocation = Path.GetFullPath(databasePath);
        _database = new LanternDbContextFactory(DatabaseLocation);
        DeviceRegistry = new(_database);
        Reports = new(_database);
        _devicePersistence = new(_database);
        _persistedHistory = new(_database, ResolveLiveDevice);
        _instanceLock = new(
            Path.Combine(directory, "instance.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        try
        {
            DeviceId = LocalDeviceIdentityProvider.LoadOrCreateDeviceId(identityPath);
            _ = new LocalDevice(DeviceId, Settings.DeviceName, 1);
            SettingsStore = new(Path.Combine(directory, "settings.json"));
            Trust = new(Path.Combine(directory, "trusted-peers.json"));
            History = new(Path.Combine(directory, "history.json"));
            Log = new(Path.Combine(directory, "logs", "lantern.jsonl"));
            _identity = PeerIdentity.LoadOrCreate(
                Path.Combine(directory, "identity.pfx"),
                DeviceId
            );
            try
            {
                Transfers = new(
                    DeviceId,
                    Settings.TcpPort,
                    transferOptions ?? Settings.ToTransferOptions(),
                    new(_identity, Trust)
                );
                Transfers.TransferChanged += OnTransferChanged;
                Transfers.IncomingTransferRequested += (_, request) =>
                    _persistedHistory.RecordIncomingRequested(request.Transfer, request.RemoteEndPoint);
                Transfers.Error += (_, error) => ReportError("transfer", error);
            }
            catch
            {
                _identity.Dispose();
                throw;
            }
        }
        catch
        {
            _instanceLock.Dispose();
            throw;
        }
    }

    public Guid DeviceId { get; }
    public string Fingerprint => _identity.Fingerprint;
    public LanternSettings Settings { get; }
    public SettingsStore SettingsStore { get; }
    public PeerTrustStore Trust { get; }
    public TransferHistory History { get; }
    public DiagnosticLog Log { get; }
    public TransferManager Transfers { get; }
    public string DatabaseLocation { get; }
    public IDbContextFactory<LanternDbContext> Database => _database;
    public DeviceRegistry DeviceRegistry { get; }
    public DevicePersistenceService DevicePersistence => _devicePersistence;
    public TransferHistoryService PersistedHistory => _persistedHistory;
    public ReportService Reports { get; }
    public Task DiscoveryCompletion => _discovery?.Completion ?? Task.CompletedTask;
    public LocalDevice? LocalDevice { get; private set; }
    public event EventHandler? DevicesChanged;
    public event EventHandler<Exception>? DiscoveryError;
    public event EventHandler<Exception>? Error;
    public event EventHandler<TransferChangedEventArgs>? NotificationRequested;

    public IReadOnlyList<Device> GetDevices() =>
        _discovery?.GetDiscoveredDevices() ?? Array.Empty<Device>();

    private Device? ResolveLiveDevice(Guid id) =>
        _discovery?.GetDiscoveredDevices().FirstOrDefault(device => device.Id == id);

    public ApplicationDiagnostics GetDiagnostics() =>
        new(
            DeviceId,
            Transfers.ListeningPort,
            _discovery?.IsRunning == true,
            GetDevices().Count,
            Transfers.GetTransfers().Count(t => !TransferHistory.IsTerminal(t.Status)),
            History.GetEntries().Count,
            Fingerprint,
            _identity.Certificate.NotAfter.ToUniversalTime(),
            Log.LogPath
        );

    public async Task StartAsync(CancellationToken token = default)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
                throw new InvalidOperationException("The application is already running.");
            // The database must be ready before any service can persist observations.
            await DatabaseInitializer.InitializeAsync(_database, token).ConfigureAwait(false);
            await _persistedHistory.RecoverInterruptedAsync(token).ConfigureAwait(false);
            await Transfers.StartAsync(token).ConfigureAwait(false);
            try
            {
                LocalDevice = new(DeviceId, Settings.DeviceName, Transfers.ListeningPort!.Value);
                if (Settings.DiscoveryEnabled)
                {
                    var discovery = new DeviceDiscovery(LocalDevice, _discoveryOptions);
                    discovery.DeviceDiscovered += (_, args) => _devicePersistence.Observe(args.Device);
                    discovery.DeviceUpdated += (_, args) => _devicePersistence.Observe(args.Device);
                    discovery.DeviceStatusChanged += (_, args) => _devicePersistence.Observe(args.Device);
                    discovery.DeviceRemoved += (_, _) => NotifyDevicesChanged();
                    discovery.Error += (_, error) => ReportError("discovery", error);
                    try
                    {
                        await discovery.StartAsync(token).ConfigureAwait(false);
                    }
                    catch
                    {
                        await discovery.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                    _discovery = discovery;
                    _sweepLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                    _sweep = _devicePersistence.RunSweepAsync(
                        GetDevices,
                        _sweepLifetime.Token
                    );
                }
                _running = true;
                WriteLog("application", "Started.");
            }
            catch
            {
                await Transfers.StopAsync().ConfigureAwait(false);
                LocalDevice = null;
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<Transfer> SendFilesAsync(
        Guid destinationId,
        IEnumerable<string> sourcePaths,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        var paths = sourcePaths.Take(Settings.MaximumFilesPerTransfer + 1).ToArray();
        if (paths.Length < 1 || paths.Length > Settings.MaximumFilesPerTransfer)
            throw new ArgumentException("Invalid file count.", nameof(sourcePaths));
        var peer =
            GetDevices()
                .SingleOrDefault(device =>
                    device.Id == destinationId && device.Status == DeviceStatus.Online
                )
            ?? throw new InvalidOperationException(
                "The selected installation is not currently online."
            );
        var files = await TransferSelection
            .FromPathsAsync(paths, Settings.ToTransferOptions(), token)
            .ConfigureAwait(false);
        return await Transfers.SendAsync(peer, files, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Retries a failed outgoing transfer when its original source files still exist and are
    /// unchanged. The failed record stays in history; the retry links back to it.
    /// </summary>
    public async Task<Transfer> RetryTransferAsync(Guid failedTransferId, CancellationToken token = default)
    {
        var source = await _persistedHistory.GetRetrySourceAsync(failedTransferId, token).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Only failed outgoing transfers with known local source files can be retried."
            );
        if (source.RemoteDeviceId == Guid.Empty)
            throw new InvalidOperationException(
                "The original device is no longer saved, so the transfer cannot be retried."
            );
        var files = new List<TransferSourceFile>();
        foreach (var file in source.Files)
        {
            var info = new FileInfo(file.LocalPath);
            if (!info.Exists)
                throw new FileNotFoundException(
                    $"The original source file no longer exists: {file.LocalPath}",
                    file.LocalPath
                );
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The original source file is no longer selectable: {file.LocalPath}");
            if (info.Length != file.FileSize)
                throw new InvalidDataException(
                    $"The original source file changed since the transfer: {file.LocalPath}"
                );
            var metadata = new TransferFile(
                Guid.NewGuid(),
                file.FileName,
                info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc)
            );
            files.Add(new TransferSourceFile(metadata, file.LocalPath));
        }
        var peer =
            GetDevices()
                .SingleOrDefault(device =>
                    device.Id == source.RemoteDeviceId && device.Status == DeviceStatus.Online
                )
            ?? throw new InvalidOperationException(
                $"{source.RemoteDeviceName} is not currently online. Retry when the device reappears."
            );
        return await Transfers
            .SendAsync(peer, files, token, retryOfTransferId: failedTransferId)
            .ConfigureAwait(false);
    }

    /// <summary>Persists a user-added (add-by-IP) device even before it is ever discovered.</summary>
    public async Task AddManualDeviceAsync(Guid deviceId, string name, string ipAddress, int port, CancellationToken token = default)
    {
        if (deviceId == Guid.Empty) throw new ArgumentException("Empty device identifier.", nameof(deviceId));
        if (deviceId == DeviceId) throw new ArgumentException("This is the local device.", nameof(deviceId));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(ipAddress);
        if (name.Length > 128 || name.Any(char.IsControl))
            throw new ArgumentException("Invalid device name.", nameof(name));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "The port must be between 1 and 65535.");
        var address = System.Net.IPAddress.Parse(ipAddress);
        var now = DateTime.UtcNow;
        await DeviceRegistry
            .UpsertObservationAsync(deviceId, name, ipAddress, port, now, manuallyAdded: true, token)
            .ConfigureAwait(false);
    }

    private void OnTransferChanged(object? sender, TransferChangedEventArgs args)
    {
        _persistedHistory.Observe(args);
        if (!TransferHistory.IsTerminal(args.Transfer.Status))
            return;
        try
        {
            History.Record(args.Transfer, args.DestinationDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportError("history", error);
        }
        WriteLog(
            "transfer",
            $"{args.Transfer.Id:D}: {args.Transfer.Status}, {args.Transfer.TransferredBytes}/{args.Transfer.TotalBytes} bytes."
        );
        if (!Settings.ShowNotifications || NotificationRequested is not { } handlers)
            return;
        foreach (EventHandler<TransferChangedEventArgs> handler in handlers.GetInvocationList())
            try
            {
                handler(this, args);
            }
            catch (Exception error)
            {
                ReportError("notification", error);
            }
    }

    private void NotifyDevicesChanged()
    {
        if (DevicesChanged is not { } handlers)
            return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                ReportError("device-observer", error);
            }
    }

    private void WriteLog(string component, string message)
    {
        try
        {
            Log.Write(component, message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
        }
    }

    private void ReportError(string component, Exception error)
    {
        WriteLog(component, error.ToString());
        if (component == "discovery" && DiscoveryError is { } discoveryHandlers)
            RaiseError(discoveryHandlers, error);
        if (Error is { } handlers)
            RaiseError(handlers, error);
    }

    private void RaiseError(EventHandler<Exception> handlers, Exception error)
    {
        foreach (EventHandler<Exception> handler in handlers.GetInvocationList())
            try
            {
                handler(this, error);
            }
            catch (Exception observer)
            {
                System.Diagnostics.Trace.TraceError(observer.ToString());
            }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            _sweepLifetime?.Cancel();
            if (_sweep is { IsCompleted: false } sweep)
            {
                try { await sweep.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            _sweep = null;
            _sweepLifetime?.Dispose();
            _sweepLifetime = null;
            if (_discovery != null)
                await _discovery.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _discovery = null;
            LocalDevice = null;
            await Transfers.StopAsync().ConfigureAwait(false);
            // Flush queued device and history observations before returning.
            await _devicePersistence.StopAsync().ConfigureAwait(false);
            await _persistedHistory.StopAsync().ConfigureAwait(false);
            _running = false;
            WriteLog("application", "Stopped.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await Transfers.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        await _devicePersistence.DisposeAsync().ConfigureAwait(false);
                        await _persistedHistory.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        _identity.Dispose();
                        _instanceLock.Dispose();
                        // Close pooled SQLite connections so the database directory can be removed.
                        if (_database is LanternDbContextFactory concrete) concrete.ClearPool();
                    }
                }
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }
}

using Lantern.Application;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.UI;

namespace Lantern.UI;

/// <summary>Device details: persisted identity, live presence, statistics and the device's transfer history.</summary>
internal sealed class DeviceDetailsWindow : Form
{
    private readonly LanternApplication _application;
    private readonly Guid _deviceId;
    private readonly ListView _history;
    private readonly TextBox _facts;

    public DeviceDetailsWindow(LanternApplication application, Guid deviceId, string displayName, string theme)
    {
        _application = application;
        _deviceId = deviceId;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"Device — {displayName}";
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(860, 620);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimumSize = new Size(700, 480);
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Auto(), Ui.Fill());
        page.Controls.Add(Ui.Label(displayName, true), 0, 0);
        _facts = new ThemedTextBox
        {
            ReadOnly = true,
            Multiline = true,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            Height = 170,
            ScrollBars = ScrollBars.Vertical,
            AccessibleName = "Device facts",
        };
        page.Controls.Add(_facts, 0, 1);
        page.Controls.Add(Ui.Label("Transfers with this device", true), 0, 2);
        _history = Ui.List(("When", 150), ("Direction", 90), ("Status", 110), ("Files", 70), ("Size", 100), ("Duration", 90));
        page.Controls.Add(_history, 0, 3);
        page.Controls.Add(Ui.Toolbar(Ui.Button("Close", (_, _) => Close())), 0, 4);
        _history.AccessibleName = "Transfers with this device";
        _history.DoubleClick += (_, _) => OpenSelectedTransfer();
        Controls.Add(page);
        Theme.Apply(this, theme);
        Shown += async (_, _) => await LoadAsync();
    }

    private void OpenSelectedTransfer()
    {
        if (_history.SelectedItems.Count == 0 || _history.SelectedItems[0].Tag is not Guid id) return;
        var details = new HistoryDetailsWindow(_application, id, ThemePreference());
        Theme.Apply(details, ThemePreference());
        details.Show(this);
    }

    private string ThemePreference() => _application.Settings.Theme;

    private async Task LoadAsync()
    {
        var device = await Task.Run(() => _application.DeviceRegistry.FindAsync(_deviceId));
        var statistics = await Task.Run(() => _application.DeviceRegistry.GetStatisticsAsync(_deviceId));
        var live = _application.GetDevices().FirstOrDefault(candidate => candidate.Id == _deviceId);
        var page = await Task.Run(() => _application.PersistedHistory.SearchAsync(
            new TransferHistoryFilter(RemoteDeviceId: _deviceId, Take: 200)));
        _facts.Text = Describe(device, live, statistics);
        _history.BeginUpdate();
        _history.Items.Clear();
        foreach (var transfer in page.Items)
        {
            var duration = transfer.StartedAtUtc is { } start && transfer.CompletedAtUtc is { } end
                ? (end - start).TotalSeconds.ToString("0.#") + " s"
                : "—";
            _history.Items.Add(new ListViewItem([
                transfer.CreatedAtUtc.ToLocalTime().ToString("g"),
                transfer.Direction == TransferRecordDirection.Incoming ? "Incoming" : "Outgoing",
                transfer.Status.ToString(),
                transfer.Files.Count.ToString(),
                Ui.Size(transfer.TotalBytes),
                duration,
            ]) { Name = transfer.Id.ToString(), Tag = transfer.Id });
        }
        _history.EndUpdate();
    }

    private static string Describe(
        DeviceEntity? saved,
        Models.Device? live,
        DeviceStatistics? statistics
    )
    {
        if (saved is null && live is null) return "This device is not saved.";
        var lines = new List<string>
        {
            $"Device ID: {(saved?.Id ?? live!.Id):D}",
            $"Name: {(saved?.DisplayName ?? live!.Name)}",
            $"Online now: {(live is { Status: Models.DeviceStatus.Online } ? "Yes" : "No")}",
            $"Favorite: {(saved is { IsFavorite: true } ? "Yes" : "No")}",
            $"Last known address: {(saved?.LastKnownIpAddress ?? live?.IpAddress.ToString() ?? "—")}:{(saved?.LastKnownPort ?? live?.Port ?? 0)}",
            $"First seen: {Format(saved?.FirstSeenAtUtc)}",
            $"Last seen: {Format(saved?.LastSeenAtUtc ?? live?.LastSeen.DateTime)}",
        };
        if (statistics is { } stats)
        {
            lines.Add($"Transfers with this device: {stats.TotalTransfers} ({stats.CompletedTransfers} completed)");
            lines.Add($"Bytes sent: {Ui.Size(stats.BytesSent)} • Bytes received: {Ui.Size(stats.BytesReceived)}");
            lines.Add($"Last successful transfer: {Format(stats.LastSuccessfulTransferAtUtc)}");
        }
        lines.Add("");
        lines.Add("Saving or favoriting a device is a convenience only; it is not a security decision.");
        return string.Join(Environment.NewLine, lines);

        static string Format(DateTime? value) => value.HasValue ? value.Value.ToLocalTime().ToString("g") : "—";
    }
}

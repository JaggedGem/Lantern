using System.Diagnostics;
using Lantern.Application;
using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.UI;

namespace Lantern.UI;

/// <summary>Read-only details of one persisted transfer: files, local paths and the event timeline.</summary>
internal sealed class HistoryDetailsWindow : Form
{
    private readonly LanternApplication _application;
    private readonly Guid _transferId;
    private readonly TextBox _facts;
    private readonly ListView _files;
    private readonly ListView _events;
    private Button _retryButton = null!, _openFolderButton = null!;
    private TransferEntity? _transfer;

    public HistoryDetailsWindow(LanternApplication application, Guid transferId, string theme)
    {
        _application = application;
        _transferId = transferId;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Transfer details";
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(880, 660);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimumSize = new Size(720, 500);
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Fill(), Ui.Auto(), Ui.Fill(), Ui.Auto());
        page.Controls.Add(Ui.Label("Transfer details", true), 0, 0);
        _facts = new ThemedTextBox
        {
            ReadOnly = true, Multiline = true, BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill, Height = 150, ScrollBars = ScrollBars.Vertical, AccessibleName = "Transfer facts",
        };
        page.Controls.Add(_facts, 0, 1);
        _files = Ui.List(("File", 330), ("Size", 100), ("Status", 100), ("SHA-256", 190), ("Saved as", 240));
        page.Controls.Add(_files, 0, 2);
        page.Controls.Add(Ui.Label("Timeline", true), 0, 3);
        _events = Ui.List(("When", 160), ("Event", 150), ("Description", 520));
        page.Controls.Add(_events, 0, 4);
        _openFolderButton = Ui.Button("Open folder", (_, _) => OpenFolder());
        var openFileButton = Ui.Button("Open file", (_, _) => OpenFirstFile());
        _retryButton = Ui.Button("Retry", async (_, _) => await RetryAsync());
        page.Controls.Add(Ui.Toolbar(_retryButton, _openFolderButton, openFileButton, Ui.Button("Close", (_, _) => Close())), 0, 5);
        Controls.Add(page);
        Theme.Apply(this, theme);
        Shown += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var transfer = await Task.Run(() => _application.PersistedHistory.GetDetailsAsync(_transferId));
        if (transfer is null)
        {
            MessageBox.Show(this, "This history record no longer exists.", "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
            return;
        }
        _transfer = transfer;
        var duration = transfer.StartedAtUtc is { } start && transfer.CompletedAtUtc is { } end
            ? $"{(end - start).TotalSeconds:0.#} s"
            : "—";
        _facts.Text =
            $"Transfer ID: {transfer.Id:D}\r\n" +
            $"Device: {transfer.RemoteDeviceName}{(string.IsNullOrEmpty(transfer.RemoteDeviceIp) ? "" : $" ({transfer.RemoteDeviceIp})")}\r\n" +
            $"Direction: {(transfer.Direction == TransferRecordDirection.Incoming ? "Incoming" : "Outgoing")} • Status: {transfer.Status}\r\n" +
            $"Created: {transfer.CreatedAtUtc.ToLocalTime():g} • Started: {Format(transfer.StartedAtUtc)} • Finished: {Format(transfer.CompletedAtUtc)}\r\n" +
            $"Size: {Ui.Size(transfer.TotalBytes)} • Transferred: {Ui.Size(transfer.TransferredBytes)} • Duration: {duration}\r\n" +
            $"Destination folder: {transfer.DestinationDirectory ?? "—"}" +
            (string.IsNullOrEmpty(transfer.ErrorMessage) ? "" : $"\r\nError: {transfer.ErrorMessage}");
        Text = $"Transfer details — {transfer.RemoteDeviceName}";
        _files.BeginUpdate();
        _files.Items.Clear();
        foreach (var file in transfer.Files)
            _files.Items.Add(new ListViewItem([
                file.FileName,
                Ui.Size(file.FileSize),
                file.Status.ToString(),
                string.IsNullOrEmpty(file.FileHash) ? "—" : file.FileHash,
                file.LocalPath ?? "—",
            ]) { Tag = file });
        _files.EndUpdate();
        _events.BeginUpdate();
        _events.Items.Clear();
        foreach (var entry in transfer.Events.OrderBy(candidate => candidate.OccurredAtUtc).ThenBy(candidate => candidate.Id))
            _events.Items.Add(new ListViewItem([
                entry.OccurredAtUtc.ToLocalTime().ToString("g"),
                entry.EventType.ToString(),
                entry.Description ?? "",
            ]));
        _events.EndUpdate();
        _openFolderButton.Enabled = Directory.Exists(transfer.DestinationDirectory);
        _retryButton.Enabled = transfer.Direction == TransferRecordDirection.Outgoing
            && transfer.Status is TransferRecordStatus.Failed or TransferRecordStatus.Cancelled;
    }

    private static string Format(DateTime? value) => value.HasValue ? value.Value.ToLocalTime().ToString("g") : "—";

    private void OpenFirstFile()
    {
        var file = _transfer?.Files.FirstOrDefault(candidate =>
            candidate.LocalPath is { } path && File.Exists(path));
        if (file?.LocalPath is not { } path)
        {
            MessageBox.Show(this,
                "No completed file from this transfer exists on this PC anymore.",
                "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            // Explicit user action only; Lantern never opens received files by itself.
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            MessageBox.Show(this, $"The file could not be opened.\r\n\r\n{error.Message}", "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OpenFolder()
    {
        if (_transfer?.DestinationDirectory is not { } directory) return;
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true, Verb = "open" });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(this, $"The folder could not be opened.\r\n\r\n{error.Message}", "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task RetryAsync()
    {
        try
        {
            await _application.RetryTransferAsync(_transferId);
            MessageBox.Show(this, "The retry was started. Track it on the Activity page.", "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error) when (error is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or ArgumentException
            or InvalidOperationException
            or System.Net.Sockets.SocketException
            or OperationCanceledException)
        {
            MessageBox.Show(this, $"The transfer could not be retried.\r\n\r\n{error.Message}", "Lantern", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}

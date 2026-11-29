using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.UI;

namespace Lantern;

/// <summary>Transfers page: the full SQLite-backed history with search, filters, sorting and paging.</summary>
public partial class MainWindow
{
    private const int HistoryPageSize = 100;
    private readonly ListView _history = Ui.List(("When", 150), ("Device", 190), ("Direction", 90), ("Files", 65), ("Size", 100), ("Duration", 90), ("Status", 110));
    private readonly TextBox _historySearch = new ThemedTextBox() { Width = 230, PlaceholderText = "Search file or device", AccessibleName = "Search history", Margin = new Padding(0, 4, 14, 4) };
    private readonly ComboBox _historyDirection = new ThemedComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120, Margin = new Padding(0, 4, 14, 4) };
    private readonly ComboBox _historyStatus = new ThemedComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130, Margin = new Padding(0, 4, 14, 4) };
    private readonly DateTimePicker _historyFrom = new() { Format = DateTimePickerFormat.Short, Width = 120, ShowCheckBox = true, Margin = new Padding(0, 4, 14, 4) };
    private readonly DateTimePicker _historyTo = new() { Format = DateTimePickerFormat.Short, Width = 120, ShowCheckBox = true, Margin = new Padding(0, 4, 14, 4) };
    private readonly ComboBox _historySort = new ThemedComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(0, 4, 14, 4) };
    private readonly Label _historyHint = Ui.Label("Every transfer is recorded here, even after a restart.");
    private int _historyTotal;
    private int _historyLoaded;
    private Button _historyMoreButton = null!, _historyRetryButton = null!;
    private System.Diagnostics.Stopwatch _historyReloadDebounce = new();

    private void BuildHistoryPage()
    {
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Fill(), Ui.Auto(), Ui.Auto());
        page.Controls.Add(Ui.Label(Ui.Text("Transfer_activity"), true), 0, 0);
        page.Controls.Add(Ui.Label("The complete history of transfers on this PC, stored locally. Double-click a row for details."), 0, 1);
        _historyDirection.Items.AddRange(["All directions", "Incoming", "Outgoing"]);
        _historyDirection.SelectedIndex = 0;
        _historyStatus.Items.AddRange(["All statuses", "Pending", "In progress", "Completed", "Failed", "Cancelled", "Rejected"]);
        _historyStatus.SelectedIndex = 0;
        _historySort.Items.AddRange(["Newest first", "Oldest first", "Largest first", "Smallest first", "By device", "By status"]);
        _historySort.SelectedIndex = 0;
        page.Controls.Add(Ui.Toolbar(_historySearch, _historyDirection, _historyStatus,
            new Label { Text = "From", AutoSize = true, Margin = new Padding(0, 9, 6, 0) }, _historyFrom,
            new Label { Text = "To", AutoSize = true, Margin = new Padding(0, 9, 6, 0) }, _historyTo, _historySort), 0, 2);
        page.Controls.Add(_history, 0, 3);
        _historyMoreButton = Ui.Button("Show older entries", async (_, _) => await LoadHistoryPageAsync(append: true));
        _historyRetryButton = Ui.Button("Retry selected", async (_, _) => await RetrySelectedHistoryAsync());
        page.Controls.Add(Ui.Toolbar(
            Ui.Button("Refresh", (_, _) => ReloadHistory()),
            _historyMoreButton,
            Ui.Button("Details", (_, _) => ShowHistoryDetails()),
            Ui.Button("Open folder", (_, _) => OpenSelectedHistoryFolder()),
            _historyRetryButton,
            Ui.Button("Delete selected", async (_, _) => await DeleteSelectedHistoryAsync()),
            Ui.Button("Clear history", async (_, _) => await ClearPersistedHistoryAsync())), 0, 4);
        page.Controls.Add(_historyHint, 0, 5);
        page.RowCount = 6;
        page.RowStyles.Add(Ui.Auto());
        _history.AccessibleName = "Transfer history";
        _history.DoubleClick += (_, _) => ShowHistoryDetails();
        _history.SelectedIndexChanged += (_, _) => UpdateHistoryActions();
        _historySearch.TextChanged += (_, _) => DebouncedHistoryReload();
        foreach (var combo in new[] { _historyDirection, _historyStatus, _historySort })
            combo.SelectedIndexChanged += (_, _) => ReloadHistory();
        _historyFrom.ValueChanged += (_, _) => ReloadHistory();
        _historyTo.ValueChanged += (_, _) => ReloadHistory();
        AddPage(Ui.Text("History"), page);
    }

    private void DebouncedHistoryReload()
    {
        if (!_historyReloadDebounce.IsRunning || _historyReloadDebounce.ElapsedMilliseconds >= 300)
        {
            _historyReloadDebounce.Restart();
            ReloadHistory();
        }
    }

    private TransferHistoryFilter HistoryFilter(int skip, int take) => new(
        Search: NullIfEmpty(_historySearch.Text),
        Direction: _historyDirection.SelectedIndex switch { 1 => TransferRecordDirection.Incoming, 2 => TransferRecordDirection.Outgoing, _ => null },
        Status: _historyStatus.SelectedIndex switch
        {
            1 => TransferRecordStatus.Pending,
            2 => TransferRecordStatus.InProgress,
            3 => TransferRecordStatus.Completed,
            4 => TransferRecordStatus.Failed,
            5 => TransferRecordStatus.Cancelled,
            6 => TransferRecordStatus.Rejected,
            _ => null,
        },
        FromUtc: _historyFrom.Checked ? _historyFrom.Value.Date : null,
        ToUtc: _historyTo.Checked ? _historyTo.Value.Date.AddDays(1) : null,
        Skip: skip,
        Take: take,
        Sort: (TransferHistorySort)Math.Max(0, _historySort.SelectedIndex)
    );

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void ReloadHistory()
    {
        _historyLoaded = 0;
        _history.Items.Clear();
        _ = LoadHistoryPageAsync(append: false);
    }

    private async Task LoadHistoryPageAsync(bool append)
    {
        if (_application is not { } application || _closing) return;
        var filter = HistoryFilter(append ? _historyLoaded : 0, HistoryPageSize);
        try
        {
            var page = await Task.Run(() => application.PersistedHistory.SearchAsync(filter));
            if (_closing) return;
            Post(() => RenderHistoryPage(page, append));
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            ShowError("The history could not be loaded.", ex);
        }
    }

    private void RenderHistoryPage(TransferHistoryPage page, bool append)
    {
        if (_closing) return;
        if (!append) _history.Items.Clear();
        _historyTotal = page.TotalCount;
        var palette = Theme.PaletteFor(_history);
        var known = _history.Items.Cast<ListViewItem>().Select(item => item.Name).ToHashSet();
        _history.BeginUpdate();
        foreach (var transfer in page.Items)
        {
            if (known.Contains(transfer.Id.ToString())) continue;
            var duration = transfer.StartedAtUtc is { } start && transfer.CompletedAtUtc is { } end
                ? $"{(end - start).TotalSeconds:0.#} s"
                : "—";
            var item = new ListViewItem([
                transfer.CreatedAtUtc.ToLocalTime().ToString("g"),
                transfer.RemoteDeviceName,
                transfer.Direction == TransferRecordDirection.Incoming ? "Incoming" : "Outgoing",
                transfer.Files.Count.ToString(),
                Ui.Size(transfer.TotalBytes),
                duration,
                transfer.Status.ToString(),
            ]) { Name = transfer.Id.ToString(), Tag = transfer.Id, ToolTipText = transfer.ErrorMessage ?? transfer.RemoteDeviceName };
            _history.Items.Add(item);
            Animations.Flash(item, WithAlpha(palette.Selection, 60), 500);
        }
        _history.EndUpdate();
        _historyLoaded = _history.Items.Count;
        _historyMoreButton.Visible = _historyLoaded < _historyTotal;
        _historyHint.Text = _historyTotal == 0
            ? "No transfers match. Completed, failed and cancelled transfers all stay in this history."
            : $"{_historyLoaded} of {_historyTotal} shown • Double-click a row for files, verification and the timeline.";
        UpdateHistoryActions();
    }

    private Guid? SelectedHistoryId =>
        _history.SelectedItems.Count > 0 && Guid.TryParse(_history.SelectedItems[0].Name, out var id) ? id : null;

    private void UpdateHistoryActions()
    {
        var selected = SelectedHistoryId;
        _historyRetryButton.Enabled = selected.HasValue;
    }

    private void ShowHistoryDetails()
    {
        if (_application is not { } application || SelectedHistoryId is not { } id) return;
        var window = new HistoryDetailsWindow(application, id, _settings.Theme);
        Theme.Apply(window, _settings.Theme);
        window.Show(this);
    }

    private void OpenSelectedHistoryFolder()
    {
        if (_application is not { } application || SelectedHistoryId is not { } id) return;
        Task.Run(async () =>
        {
            var details = await application.PersistedHistory.GetDetailsAsync(id);
            return details?.DestinationDirectory;
        }).ContinueWith(task => Post(() =>
        {
            if (task.Result is { } folder) _ = OpenFolderAsync(folder);
        }), TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task RetrySelectedHistoryAsync()
    {
        if (_application is not { } application || SelectedHistoryId is not { } id) return;
        try
        {
            await application.RetryTransferAsync(id);
            _settingsHint.Text = "Retry started. Track it on the Activity page.";
            _tabs.SelectedTab = _tabs.TabPages.Cast<TabPage>().First(page => page.Text == Ui.Text("Activity"));
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            ShowError(
                ex is FileNotFoundException
                    ? "The original source file no longer exists, so this transfer cannot be retried."
                    : "The transfer could not be retried.",
                ex);
        }
    }

    private async Task DeleteSelectedHistoryAsync()
    {
        if (_application is not { } application || SelectedHistoryId is not { } id) return;
        var confirm = MessageBox.Show(this,
            "Delete this history record?\r\n\r\nOnly the record is removed. Files you received or sent stay untouched.",
            "Delete history entry", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (confirm != DialogResult.OK) return;
        try
        {
            var deleted = await Task.Run(() => application.PersistedHistory.DeleteAsync(id));
            if (!deleted) return;
            Animations.FadeOutAndRemove(_history, id.ToString());
            _historyTotal = Math.Max(0, _historyTotal - 1);
            _historyHint.Text = $"{_historyLoaded} of {_historyTotal} shown";
        }
        catch (Exception ex) when (IsUserError(ex)) { ShowError("The history record could not be deleted.", ex); }
    }

    private async Task ClearPersistedHistoryAsync()
    {
        if (_application is not { } application) return;
        var confirm = MessageBox.Show(this,
            "Clear the entire transfer history?\r\n\r\nHistory records and their timelines are deleted. Files on disk are never deleted by Lantern.",
            "Clear history", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (confirm != DialogResult.OK) return;
        try
        {
            var removed = await Task.Run(() => application.PersistedHistory.ClearAsync());
            ReloadHistory();
            _historyHint.Text = $"{removed} history record(s) cleared. Files on disk were not touched.";
        }
        catch (Exception ex) when (IsUserError(ex)) { ShowError("The history could not be cleared.", ex); }
    }
}

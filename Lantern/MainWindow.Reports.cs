using System.Diagnostics;
using Lantern.Data.Services;
using Lantern.UI;

namespace Lantern;

/// <summary>Reports page: real database statistics over the persisted transfer history with CSV export.</summary>
public partial class MainWindow
{
    private readonly ComboBox _reportRange = new ThemedComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, Margin = new Padding(0, 4, 14, 4) };
    private readonly ComboBox _reportBucket = new ThemedComboBox() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Margin = new Padding(0, 4, 14, 4) };
    private readonly TextBox _reportSummary = new ThemedTextBox
    {
        ReadOnly = true,
        Multiline = true,
        BorderStyle = BorderStyle.None,
        ScrollBars = ScrollBars.Vertical,
        AccessibleName = "Transfer summary",
        BackColor = ThemePalette.Light.Surface,
    };
    private readonly ListView _reportDevices = SetName(Ui.List(("Device", 220), ("Transfers", 90), ("Completed", 90), ("Sent", 110), ("Received", 110), ("Last success", 140)), "Most active devices");
    private readonly ListView _reportTypes = SetName(Ui.List(("Extension", 140), ("Files", 90), ("Total size", 130), ("Average size", 130)), "File types");
    private readonly ListView _reportTimeline = SetName(Ui.List(("Period", 130), ("Transfers", 90), ("Incoming", 90), ("Outgoing", 90), ("Completed bytes", 130)), "Volume over time");
    private readonly ListView _reportFailures = SetName(Ui.List(("When", 130), ("Device", 180), ("Direction", 90), ("Progress", 150), ("Error", 420)), "Failed transfers");
    private readonly Label _reportHint = Ui.Label("");
    private Button _refreshReportsButton = null!;

    private void BuildReportsPage()
    {
        // Percent rows must sum to 100; every inner panel declares explicit RowStyles so
        // docked ListViews keep their share of the height (AutoSize rows collapse them).
        // Section chrome is compact (title and export button share one row) so the lists
        // keep usable height even in short windows.
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Auto(), Percent(40), Percent(32), Percent(28), Ui.Auto());
        page.Padding = new Padding(24, 12, 24, 12);
        page.Controls.Add(Ui.Label("Reports", true), 0, 0);
        page.Controls.Add(Ui.Label("Statistics are computed by database queries over your local transfer history."), 0, 1);
        _reportRange.Items.AddRange(["All time", "Last 7 days", "Last 30 days", "This month"]);
        _reportRange.SelectedIndex = 0;
        _reportBucket.Items.AddRange(["Daily", "Weekly", "Monthly"]);
        _reportBucket.SelectedIndex = 0;
        _refreshReportsButton = Ui.Button("Refresh", async (_, _) => await RefreshReportsAsync(), true);
        page.Controls.Add(Ui.Toolbar(new Label { Text = "Range", AutoSize = true, Margin = new Padding(0, 9, 8, 0) },
            _reportRange, new Label { Text = "Timeline", AutoSize = true, Margin = new Padding(0, 9, 8, 0) },
            _reportBucket, _refreshReportsButton,
            Ui.Button("Export summary CSV", async (_, _) => await ExportAsync(SummaryCsv, "lantern-summary"))), 0, 2);
        var top = Grid(55, 45);
        top.Controls.Add(WrapReport("Transfer summary", _reportSummary), 0, 0);
        top.Controls.Add(WrapList("Most active devices", _reportDevices, () => ExportAsync(DeviceCsv, "lantern-devices")), 1, 0);
        var middle = Grid(50, 50);
        middle.Controls.Add(WrapList("File types", _reportTypes, () => ExportAsync(TypesCsv, "lantern-file-types")), 0, 0);
        middle.Controls.Add(WrapList("Volume over time", _reportTimeline, () => ExportAsync(TimelineCsv, "lantern-timeline")), 1, 0);
        page.Controls.Add(top, 0, 3);
        page.Controls.Add(middle, 0, 4);
        page.Controls.Add(WrapList("Failed transfers", _reportFailures, () => ExportAsync(FailuresCsv, "lantern-failures")), 0, 5);
        page.Controls.Add(_reportHint, 0, 6);
        _reportRange.SelectedIndexChanged += async (_, _) => await RefreshReportsAsync();
        _reportBucket.SelectedIndexChanged += async (_, _) => await RefreshReportsAsync();
        AddPage(Ui.Text("Reports"), page);
    }

    private static RowStyle Percent(int share) => new(SizeType.Percent, share);

    private static ListView SetName(ListView list, string name) { list.AccessibleName = name; return list; }

    private static TableLayoutPanel Grid(int firstShare, int secondShare)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, firstShare));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, secondShare));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return panel;
    }

    /// <summary>Compact section heading: smaller than page titles to leave room for the tables.</summary>
    private static Label SectionTitle(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Dock = DockStyle.Fill,
        Font = new Font("Segoe UI", 12.5f, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 6),
    };

    private static TableLayoutPanel WrapReport(string title, Control content)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(0, 0, 12, 0), Margin = new Padding(0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(Ui.Auto()); panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.Controls.Add(SectionTitle(title), 0, 0);
        content.Dock = DockStyle.Fill;
        content.Margin = new Padding(0, 0, 12, 10);
        panel.Controls.Add(content, 0, 1);
        return panel;
    }

    /// <summary>One report section: a compact header row (title left, export right) and the table.</summary>
    private static TableLayoutPanel WrapList(string title, ListView list, Func<Task> export)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(0, 0, 12, 0), Margin = new Padding(0) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(Ui.Auto()); panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 4), AutoSize = true };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(Ui.Auto());
        header.Controls.Add(SectionTitle(title), 0, 0);
        var button = Ui.Button("Export CSV", async (_, _) => await export());
        button.Margin = new Padding(0, 0, 0, 4);
        header.Controls.Add(button, 1, 0);
        panel.Controls.Add(header, 0, 0);
        list.Dock = DockStyle.Fill;
        list.Margin = new Padding(0, 0, 12, 6);
        panel.Controls.Add(list, 0, 1);
        return panel;
    }

    private ReportRange SelectedRange
    {
        get
        {
            var today = DateTime.Today;
            return _reportRange.SelectedIndex switch
            {
                1 => new ReportRange(today.AddDays(-7), DateTime.MaxValue),
                2 => new ReportRange(today.AddDays(-30), DateTime.MaxValue),
                3 => new ReportRange(new DateTime(today.Year, today.Month, 1), DateTime.MaxValue),
                _ => ReportRange.All,
            };
        }
    }

    private async Task RefreshReportsAsync()
    {
        if (_application is not { } application || _closing) return;
        _refreshReportsButton.Enabled = false;
        var range = SelectedRange;
        var bucket = (TimeBucket)Math.Max(0, _reportBucket.SelectedIndex);
        try
        {
            var summary = await Task.Run(() => application.Reports.GetSummaryAsync(range));
            var devices = await Task.Run(() => application.Reports.GetDeviceActivityAsync(range));
            var types = await Task.Run(() => application.Reports.GetFileTypeDistributionAsync(range));
            var timeline = await Task.Run(() => application.Reports.GetVolumeOverTimeAsync(range, bucket));
            var failures = await Task.Run(() => application.Reports.GetFailedTransfersAsync(range));
            if (_closing) return;
            Post(() =>
            {
                RenderSummary(summary);
                RenderDeviceRows(devices);
                RenderTypeRows(types);
                RenderTimelineRows(timeline);
                RenderFailureRows(failures);
            });
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            ShowError("The reports could not be computed.", ex);
        }
        finally
        {
            Post(() => _refreshReportsButton.Enabled = true);
        }
    }

    private void RenderSummary(TransferSummary summary)
    {
        var duration = summary.AverageDurationSeconds is { } seconds ? $"{seconds:0.#} s" : "—";
        var speed = summary.AverageSpeedBytesPerSecond is { } bytes ? $"{Ui.Size((long)bytes)} / s" : "—";
        var rate = summary.CompletionRatePercent is { } percent ? $"{percent:0.#} %" : "—";
        _reportSummary.Text =
            $"Choose a range and refresh to compute statistics.\r\n\r\n" +
            $"Transfers: {summary.TotalTransfers}  (incoming {summary.IncomingTransfers} • outgoing {summary.OutgoingTransfers})\r\n" +
            $"Completed: {summary.CompletedTransfers} • Failed: {summary.FailedTransfers} • Cancelled: {summary.CancelledTransfers} • Rejected: {summary.RejectedTransfers}\r\n" +
            $"Pending: {summary.PendingTransfers} • In progress: {summary.InProgressTransfers}\r\n" +
            $"Files transferred: {summary.TotalFilesTransferred}\r\n" +
            $"Bytes sent: {Ui.Size(summary.BytesSent)} • Bytes received: {Ui.Size(summary.BytesReceived)}\r\n" +
            $"Average duration: {duration} • Average speed: {speed}\r\n" +
            $"Completion rate: {rate}";
    }

    private void RenderDeviceRows(IReadOnlyList<DeviceActivityRow> rows)
    {
        _reportDevices.BeginUpdate();
        _reportDevices.Items.Clear();
        foreach (var row in rows)
            _reportDevices.Items.Add(new ListViewItem([
                row.DeviceName,
                row.Transfers.ToString(),
                row.CompletedTransfers.ToString(),
                Ui.Size(row.BytesSent),
                Ui.Size(row.BytesReceived),
                row.LastSuccessfulTransferAtUtc?.ToLocalTime().ToString("g") ?? "—",
            ]) { Tag = row });
        _reportDevices.EndUpdate();
    }

    private void RenderTypeRows(IReadOnlyList<FileTypeRow> rows)
    {
        _reportTypes.BeginUpdate();
        _reportTypes.Items.Clear();
        foreach (var row in rows)
            _reportTypes.Items.Add(new ListViewItem([
                row.Extension,
                row.Files.ToString(),
                Ui.Size(row.TotalBytes),
                Ui.Size((long)row.AverageFileBytes),
            ]) { Tag = row });
        _reportTypes.EndUpdate();
    }

    private void RenderTimelineRows(IReadOnlyList<TimeSeriesRow> rows)
    {
        _reportTimeline.BeginUpdate();
        _reportTimeline.Items.Clear();
        foreach (var row in rows)
            _reportTimeline.Items.Add(new ListViewItem([
                row.PeriodStartUtc.ToLocalTime().ToString("d"),
                row.Transfers.ToString(),
                row.Incoming.ToString(),
                row.Outgoing.ToString(),
                Ui.Size(row.Bytes),
            ]) { Tag = row });
        _reportTimeline.EndUpdate();
        _reportHint.Text = rows.Count == 0 ? "No data in the selected range." : $"{rows.Count} period(s) shown.";
    }

    private void RenderFailureRows(IReadOnlyList<FailedTransferRow> rows)
    {
        _reportFailures.BeginUpdate();
        _reportFailures.Items.Clear();
        foreach (var row in rows)
            _reportFailures.Items.Add(new ListViewItem([
                row.CreatedAtUtc.ToLocalTime().ToString("g"),
                row.RemoteDeviceName,
                row.Direction,
                $"{Ui.Size(row.TransferredBytes)} / {Ui.Size(row.TotalBytes)}",
                row.ErrorMessage ?? "—",
            ]) { Tag = row });
        _reportFailures.EndUpdate();
    }

    private string RangeLabel() => _reportRange.SelectedItem as string ?? "All time";

    private string SummaryCsv()
    {
        if (_application is not { } application) return string.Empty;
        var summary = application.Reports.GetSummaryAsync(SelectedRange).GetAwaiter().GetResult();
        return CsvExport.Build(
            $"Lantern transfer summary ({RangeLabel()}, generated {DateTime.Now:yyyy-MM-dd HH:mm})",
            ["Metric", "Value"],
            [
                ["Total transfers", CsvExport.Number(summary.TotalTransfers)],
                ["Completed", CsvExport.Number(summary.CompletedTransfers)],
                ["Failed", CsvExport.Number(summary.FailedTransfers)],
                ["Rejected", CsvExport.Number(summary.RejectedTransfers)],
                ["Cancelled", CsvExport.Number(summary.CancelledTransfers)],
                ["Pending", CsvExport.Number(summary.PendingTransfers)],
                ["In progress", CsvExport.Number(summary.InProgressTransfers)],
                ["Incoming", CsvExport.Number(summary.IncomingTransfers)],
                ["Outgoing", CsvExport.Number(summary.OutgoingTransfers)],
                ["Bytes received", CsvExport.Number(summary.BytesReceived)],
                ["Bytes sent", CsvExport.Number(summary.BytesSent)],
                ["Files transferred", CsvExport.Number(summary.TotalFilesTransferred)],
                ["Average duration (s)", CsvExport.Number(summary.AverageDurationSeconds)],
                ["Average speed (bytes/s)", CsvExport.Number(summary.AverageSpeedBytesPerSecond)],
                ["Completion rate (%)", CsvExport.Number(summary.CompletionRatePercent)],
            ]
        );
    }

    private string DeviceCsv()
    {
        if (_application is not { } application) return string.Empty;
        var rows = application.Reports.GetDeviceActivityAsync(SelectedRange).GetAwaiter().GetResult();
        return CsvExport.Build(
            $"Lantern device activity ({RangeLabel()})",
            ["Device", "Transfers", "Completed", "Bytes sent", "Bytes received", "Last successful transfer (UTC)"],
            rows.Select(row => (IReadOnlyList<string?>)[
                row.DeviceName,
                CsvExport.Number(row.Transfers),
                CsvExport.Number(row.CompletedTransfers),
                CsvExport.Number(row.BytesSent),
                CsvExport.Number(row.BytesReceived),
                row.LastSuccessfulTransferAtUtc is { } time ? CsvExport.Timestamp(time) : "",
            ])
        );
    }

    private string TypesCsv()
    {
        if (_application is not { } application) return string.Empty;
        var rows = application.Reports.GetFileTypeDistributionAsync(SelectedRange).GetAwaiter().GetResult();
        return CsvExport.Build(
            $"Lantern file type distribution ({RangeLabel()})",
            ["Extension", "Files", "Total bytes", "Average bytes"],
            rows.Select(row => (IReadOnlyList<string?>)[
                row.Extension,
                CsvExport.Number(row.Files),
                CsvExport.Number(row.TotalBytes),
                CsvExport.Number(row.AverageFileBytes),
            ])
        );
    }

    private string TimelineCsv()
    {
        if (_application is not { } application) return string.Empty;
        var bucket = (TimeBucket)Math.Max(0, _reportBucket.SelectedIndex);
        var rows = application.Reports.GetVolumeOverTimeAsync(SelectedRange, bucket).GetAwaiter().GetResult();
        return CsvExport.Build(
            $"Lantern transfer volume over time ({bucket}, {RangeLabel()})",
            ["Period start (UTC)", "Transfers", "Incoming", "Outgoing", "Completed bytes"],
            rows.Select(row => (IReadOnlyList<string?>)[
                CsvExport.Timestamp(row.PeriodStartUtc),
                CsvExport.Number(row.Transfers),
                CsvExport.Number(row.Incoming),
                CsvExport.Number(row.Outgoing),
                CsvExport.Number(row.Bytes),
            ])
        );
    }

    private string FailuresCsv()
    {
        if (_application is not { } application) return string.Empty;
        var rows = application.Reports.GetFailedTransfersAsync(SelectedRange).GetAwaiter().GetResult();
        return CsvExport.Build(
            $"Lantern failed transfers ({RangeLabel()})",
            ["Created (UTC)", "Device", "Direction", "Total bytes", "Transferred bytes", "Error"],
            rows.Select(row => (IReadOnlyList<string?>)[
                CsvExport.Timestamp(row.CreatedAtUtc),
                row.RemoteDeviceName,
                row.Direction,
                CsvExport.Number(row.TotalBytes),
                CsvExport.Number(row.TransferredBytes),
                row.ErrorMessage ?? "",
            ])
        );
    }

    private async Task ExportAsync(Func<string> build, string stem)
    {
        if (_closing || _exporting) return;
        _exporting = true;
        try
        {
            var path = await Task.Run(() =>
            {
                var directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Lantern reports"
                );
                Directory.CreateDirectory(directory);
                var candidate = Path.Combine(directory, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
                return candidate;
            });
            var content = await Task.Run(build);
            if (string.IsNullOrEmpty(content)) throw new InvalidOperationException("Nothing to export yet.");
            // UTF-8 with BOM so spreadsheet tools detect the encoding.
            await File.WriteAllTextAsync(path, content, new System.Text.UTF8Encoding(true));
            _reportHint.Text = $"Exported to {path}";
            try
            {
                Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(path)!, UseShellExecute = true, Verb = "open" });
            }
            catch (System.ComponentModel.Win32Exception) { /* Explorer unavailable; the path is shown above. */ }
        }
        catch (Exception ex) when (IsUserError(ex))
        {
            ShowError("The report could not be exported.", ex);
        }
        finally
        {
            _exporting = false;
        }
    }

    private bool _exporting;
}

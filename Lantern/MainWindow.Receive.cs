using Lantern.Models;
using Lantern.Transfers;
using Lantern.UI;

namespace Lantern;

/// <summary>Receive page: incoming requests, receive progress and the destination folder.</summary>
public partial class MainWindow
{
    private readonly ListView _receive = Ui.List(("Sender", 210), ("Status", 150), ("Progress", 170), ("Files", 90), ("Total", 110), ("Started", 140));
    private readonly Label _receiveHint = Ui.Label("Incoming transfers always ask for your approval before anything is saved.");
    private Button _showPromptButton = null!, _cancelReceiveButton = null!, _openReceiveButton = null!;

    private void BuildReceivePage()
    {
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Fill(), Ui.Auto(), Ui.Auto());
        page.Controls.Add(Ui.Label(Ui.Text("Receive_files"), true), 0, 0);
        page.Controls.Add(Ui.Label(
            "Files arrive only after you approve a request. They are verified with SHA-256 and saved into a new folder inside the receive folder."), 0, 1);
        page.Controls.Add(_receive, 0, 2);
        _showPromptButton = Ui.Button("Show request", (_, _) => ShowPendingRequest());
        _cancelReceiveButton = Ui.Button(Ui.Text("Cancel_transfer"), (_, _) => CancelSelectedReceive());
        _openReceiveButton = Ui.Button(Ui.Text("Open_receive_folder"), async (_, _) => await OpenFolderAsync(_settings.DownloadDirectory));
        page.Controls.Add(Ui.Toolbar(_showPromptButton, _cancelReceiveButton, _openReceiveButton), 0, 3);
        page.Controls.Add(_receiveHint, 0, 4);
        _receive.AccessibleName = "Incoming transfers";
        _receive.SelectedIndexChanged += (_, _) => UpdateReceiveActions();
        AddPage(Ui.Text("Receive"), page);
    }

    private IEnumerable<TransferRow> ReceiveRows =>
        _transfers.Values.Where(row => row.Direction == TransferDirection.Receiving)
            .OrderByDescending(row => row.StartedAt);

    private void RenderReceivePage()
    {
        if (_closing) return;
        var rows = ReceiveRows.ToArray();
        var visible = rows.Select(row => row.Id.ToString()).ToHashSet();
        foreach (var stale in _receive.Items.Cast<ListViewItem>().Where(item => !visible.Contains(item.Name)).ToArray())
            _receive.Items.Remove(stale);
        var palette = Theme.PaletteFor(_receive);
        foreach (var row in rows)
        {
            var values = new[]
            {
                row.Peer,
                Ui.Status(row.State),
                row.TotalBytes == 0 ? row.State.ToString() : $"{row.Percent}% • {Ui.Size(row.BytesTransferred)} / {Ui.Size(row.TotalBytes)}",
                row.Files,
                Ui.Size(row.TotalBytes),
                row.StartedAt.LocalDateTime.ToString("g"),
            };
            var item = _receive.Items[row.Id.ToString()];
            if (item is null)
            {
                item = new ListViewItem(values) { Name = row.Id.ToString(), Tag = row };
                _receive.Items.Insert(0, item);
                Animations.Flash(item, WithAlpha(palette.Selection, 70));
            }
            else
            {
                var changed = item.SubItems[1].Text != values[1] || item.SubItems[2].Text != values[2];
                for (var index = 0; index < values.Length; index++) item.SubItems[index].Text = values[index];
                item.Tag = row;
                if (changed)
                    Animations.Flash(item, row.State == TransferStatus.Failed
                        ? palette.Danger
                        : row.State == TransferStatus.Completed ? palette.Success : WithAlpha(palette.Selection, 70), 500);
            }
            item.ToolTipText = row.Error ?? row.Files;
        }
        var pending = rows.Count(row => row.State == TransferStatus.WaitingForAcceptance);
        var active = rows.Count(row => !row.IsFinished);
        _receiveHint.Text = rows.Length == 0
            ? "Nothing to receive yet. When someone sends you files, the request appears here and in a prompt."
            : pending > 0
                ? $"{pending} request(s) waiting for your decision."
                : $"{active} active • {rows.Count(row => row.IsFinished)} finished.";
        UpdateReceiveActions();
    }

    private TransferRow? SelectedReceive =>
        _receive.SelectedItems.Count > 0 ? _receive.SelectedItems[0].Tag as TransferRow : null;

    private void UpdateReceiveActions()
    {
        var selected = SelectedReceive;
        _showPromptButton.Enabled = _incomingDialogs.Count > 0;
        _cancelReceiveButton.Enabled = selected is { IsFinished: false };
        _openReceiveButton.Enabled = true;
    }

    private void ShowPendingRequest()
    {
        if (_incomingDialogs.Count == 0) return;
        var dialog = _incomingDialogs.Values.First();
        ShowMainWindow();
        dialog.Activate();
    }

    private void CancelSelectedReceive()
    {
        if (SelectedReceive is { IsFinished: false } row) _application?.Transfers.Cancel(row.Id);
    }
}

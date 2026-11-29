using Lantern.Data.Entities;
using Lantern.Data.Services;
using Lantern.Models;
using Lantern.UI;

namespace Lantern;

/// <summary>Devices page: the saved device registry combined with live discovery presence.</summary>
public partial class MainWindow
{
    private readonly Dictionary<Guid, DeviceEntity> _savedDevices = new();
    private ComboBox _deviceSort = null!;
    private CheckBox _favoritesOnly = null!;
    private Button _renameDeviceButton = null!, _forgetDeviceButton = null!, _favoriteDeviceButton = null!, _deviceDetailsButton = null!, _pairDeviceMenuButton = null!;

    private void BuildDevicesPage()
    {
        var page = Ui.Page(Ui.Auto(), Ui.Auto(), Ui.Auto(), Ui.Fill(), Ui.Auto(), Ui.Auto());
        page.Controls.Add(Ui.Label(Ui.Text("Devices_nearby"), true), 0, 0);
        page.Controls.Add(Ui.Label(
            "Saved devices stay in the list even when they leave the network. Online devices are visible on this LAN right now."), 0, 1);
        _favoritesOnly = new ThemedCheckBox { Text = "Favorites only", AutoSize = true, Margin = new Padding(0, 8, 14, 4) };
        _deviceSort = new ThemedComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170, Margin = new Padding(0, 4, 14, 4) };
        _deviceSort.Items.AddRange(["Favorites first", "Name", "Recently seen", "Oldest first"]);
        _deviceSort.SelectedIndex = 0;
        _chooseDeviceButton = Ui.Button(Ui.Text("Send_to_selected"), async (_, _) => await ChooseDeviceAsync(), true);
        _pairDeviceMenuButton = Ui.Button(Ui.Text("Pair_device"), async (_, _) => await PairDeviceAsync(SelectedDevice));
        page.Controls.Add(Ui.Toolbar(_search, _deviceSort, _favoritesOnly, _chooseDeviceButton,
            Ui.Button(Ui.Text("Refresh"), (_, _) => { RefreshDevices(); RefreshSavedDevices(); }),
            _pairDeviceMenuButton,
            Ui.Button(Ui.Text("Add_by_IP"), (_, _) => AddManualDevice())), 0, 2);
        page.Controls.Add(_devices, 0, 3);
        page.Controls.Add(Ui.Toolbar(
            _favoriteDeviceButton = Ui.Button("Favorite", async (_, _) => await ToggleFavoriteAsync()),
            _renameDeviceButton = Ui.Button("Rename", async (_, _) => await RenameDeviceAsync()),
            _deviceDetailsButton = Ui.Button("Details", (_, _) => ShowDeviceDetails()),
            _forgetDeviceButton = Ui.Button("Forget", async (_, _) => await ForgetDeviceAsync())), 0, 4);
        page.Controls.Add(_deviceHint, 0, 5);
        _devices.AccessibleName = "Devices";
        _deviceSort.SelectedIndexChanged += (_, _) => RefreshSavedDevices();
        _favoritesOnly.CheckedChanged += (_, _) => RefreshSavedDevices();
        _devices.SelectedIndexChanged += (_, _) => UpdateDeviceActions();
        AddPage(Ui.Text("Nearby_devices"), page);
    }

    private void RefreshSavedDevices()
    {
        if (_application is not { } application || _closing) return;
        var sort = (DeviceSort)Math.Max(0, _deviceSort.SelectedIndex);
        var favoritesOnly = _favoritesOnly.Checked;
        var search = _search.Text.Trim();
        Task.Run(async () =>
        {
            try { return await application.DeviceRegistry.SearchAsync(search, favoritesOnly, sort); }
            catch (Exception error) { application.Log.Write("devices", error.ToString()); return null; }
        }).ContinueWith(task => Post(() =>
        {
            if (_closing || task.Result is null) return;
            _savedDevices.Clear();
            foreach (var device in task.Result) _savedDevices[device.Id] = device;
            RenderDevices();
        }), TaskScheduler.FromCurrentSynchronizationContext());
    }

    private async Task ToggleFavoriteAsync()
    {
        if (_application is not { } application || SelectedDevice is not { } device) return;
        var target = !(_savedDevices.GetValueOrDefault(device.Id)?.IsFavorite ?? false);
        try { await Task.Run(() => application.DeviceRegistry.SetFavoriteAsync(device.Id, target)); }
        catch (Exception ex) when (IsUserError(ex)) { ShowError("The favorite could not be saved.", ex); }
        RefreshSavedDevices();
    }

    private async Task RenameDeviceAsync()
    {
        if (_application is not { } application || SelectedDevice is not { } device) return;
        var saved = _savedDevices.GetValueOrDefault(device.Id);
        using var dialog = new PromptDialog(
            "Rename device",
            $"Display name for {device.Id:D}",
            saved?.CustomName ?? saved?.AdvertisedName ?? device.Name);
        Theme.Apply(dialog, _settings.Theme);
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.Value)) return;
        try { await Task.Run(() => application.DeviceRegistry.SetCustomNameAsync(device.Id, dialog.Value.Trim())); }
        catch (Exception ex) when (IsUserError(ex)) { ShowError("The name could not be saved.", ex); }
        RefreshSavedDevices();
    }

    private async Task ForgetDeviceAsync()
    {
        if (_application is not { } application || SelectedDevice is not { } device) return;
        var confirm = MessageBox.Show(this,
            $"Forget {device.Name}?\r\n\r\nThe saved entry is removed, but past transfers stay in the history and no files are deleted.",
            "Forget device", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (confirm != DialogResult.OK) return;
        try { await Task.Run(() => application.DeviceRegistry.ForgetAsync(device.Id)); }
        catch (Exception ex) when (IsUserError(ex)) { ShowError("The device could not be forgotten.", ex); }
        _manualDevices.Remove(device.Id);
        RefreshSavedDevices();
        Animations.FadeOutAndRemove(_devices, device.Id.ToString());
    }

    private void ShowDeviceDetails()
    {
        if (_application is not { } application || SelectedDevice is not { } device) return;
        var saved = _savedDevices.GetValueOrDefault(device.Id);
        var window = new DeviceDetailsWindow(application, device.Id, saved?.DisplayName ?? device.Name, _settings.Theme);
        Theme.Apply(window, _settings.Theme);
        window.Show(this);
    }

    private void UpdateDeviceActions()
    {
        var device = SelectedDevice;
        var saved = device is null ? null : _savedDevices.GetValueOrDefault(device.Id);
        var hasSelection = device is not null;
        _favoriteDeviceButton.Enabled = hasSelection;
        _renameDeviceButton.Enabled = hasSelection;
        _forgetDeviceButton.Enabled = hasSelection;
        _deviceDetailsButton.Enabled = hasSelection;
        _pairDeviceMenuButton.Enabled = device is { Status: DeviceStatus.Online };
        _favoriteDeviceButton.Text = saved is { IsFavorite: true } ? "Unfavorite" : "Favorite";
    }
}
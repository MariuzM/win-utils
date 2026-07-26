using System.Windows;
using System.Windows.Controls;
using WinUtils.Controls;
using WinUtils.Services;

// Wpf.Ui.Controls ships its own MessageBox; keep the familiar Win32 dialogs.
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace WinUtils.Views;

public partial class DebloatPage : UserControl
{
    private readonly OneDriveRemover _oneDrive = new();
    private readonly CopilotRemover _copilot = new();
    private readonly BrowserManager _browsers = new();
    private readonly NvidiaOptimizer _nvidia = new();
    private bool _busy;
    private bool _edgeInstalled;
    private bool _nvidiaInstalled;
    private int? _oneDrivePending;
    private int? _copilotPending;
    private int? _edgePending;
    private int? _nvidiaPending;

    public DebloatPage()
    {
        InitializeComponent();
        _edgeInstalled = _browsers.IsEdgeInstalled();
        EdgeStatusText.Text = _edgeInstalled
            ? _browsers.EdgeVersion() is { } v ? $"Installed — v{v}" : "Installed"
            : "Not installed — scan to check for leftovers";
        _nvidiaInstalled = NvidiaOptimizer.IsInstalled();
        NvidiaStatusText.Text = _nvidiaInstalled
            ? "Not scanned"
            : "No NVIDIA software found on this PC";
        RefreshDeviceApps();
        RefreshControls();
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        _oneDrivePending = await ToolRow.ScanAsync(
            () => _oneDrive.Scan(), OneDriveStatusText, OneDriveList, OneDriveResults,
            "Nothing found — OneDrive is fully removed", "remove");
        _copilotPending = await ToolRow.ScanAsync(
            () => _copilot.Scan(), CopilotStatusText, CopilotList, CopilotResults,
            "Nothing found — Copilot is fully removed", "remove");
        (_edgeInstalled, var version) = await Task.Run(() => (_browsers.IsEdgeInstalled(), _browsers.EdgeVersion()));
        _edgePending = await ToolRow.ScanAsync(
            () => new EdgeLeftoverScanner().Scan(), EdgeStatusText, EdgeList, EdgeResults,
            "Nothing found — Edge is fully removed", "remove");
        if (_edgeInstalled)
        {
            var installed = version is null ? "Installed" : $"Installed — v{version}";
            EdgeStatusText.Text = _edgePending > 0
                ? $"{installed} · {ToolRow.Plural(_edgePending.Value, "leftover item")} found"
                : installed;
        }
        await ScanNvidiaAsync();
        RefreshDeviceApps();
        SetBusy(false);
    }

    private async void OnOneDriveRemoveClick(object sender, RoutedEventArgs e)
    {
        var confirmed = Confirm(
            "Remove OneDrive",
            "Remove OneDrive and delete its leftover folders?\n\n"
                + "This includes your user OneDrive folder and anything still in it.");
        if (!confirmed)
            return;

        SetBusy(true);
        await Task.Run(() => _oneDrive.Apply());
        _oneDrivePending = await ToolRow.ScanAsync(
            () => _oneDrive.Scan(), OneDriveStatusText, OneDriveList, OneDriveResults,
            "Removed — nothing left behind", "remove");
        SetBusy(false);
    }

    private async void OnCopilotRemoveClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await Task.Run(() => _copilot.Apply());
        _copilotPending = await ToolRow.ScanAsync(
            () => _copilot.Scan(), CopilotStatusText, CopilotList, CopilotResults,
            "Removed — nothing left behind", "remove");
        SetBusy(false);
    }

    private async void OnEdgeRemoveClick(object sender, RoutedEventArgs e)
    {
        var confirmed = Confirm(
            "Completely remove Microsoft Edge",
            "Completely remove Microsoft Edge and block it from silently reinstalling?\n\n"
                + "This also cleans Edge's leftover files, registry keys, tasks, services and shortcuts. "
                + "The WebView2 runtime is kept so apps that embed it continue working. "
                + "Make sure another browser is installed first.");
        if (!confirmed)
            return;

        SetBusy(true);
        var result = await Task.Run(() =>
        {
            var removal = _browsers.IsEdgeInstalled() ? _browsers.RemoveEdge() : null;
            new EdgeLeftoverScanner().Clean();
            return removal;
        });
        _edgeInstalled = result is { Ok: true } ? false : await Task.Run(() => _browsers.IsEdgeInstalled());
        _edgePending = await ToolRow.ScanAsync(
            () => new EdgeLeftoverScanner().Scan(), EdgeStatusText, EdgeList, EdgeResults,
            "Removed — nothing left behind. WebView2 was kept.", "remove");
        if (_edgeInstalled)
            EdgeStatusText.Text = result is { Ok: false }
                ? $"{result.Title} — {result.Message}"
                : "Still installed — try again after a restart";
        else if (_edgePending > 0)
            EdgeStatusText.Text = $"{ToolRow.Plural(_edgePending.Value, "leftover item")} remain — restart Windows, then remove again";
        SetBusy(false);
    }

    private async void OnNvidiaDisableClick(object sender, RoutedEventArgs e)
    {
        var extra = NvidiaDisplayCheck.IsChecked == true
            ? "\n\nThe display driver container is included, so the NVIDIA Control Panel and DSR/image "
                + "sharpening will stop working too. Your monitors and games are not affected."
            : "";

        var confirmed = Confirm(
            "Disable NVIDIA background apps",
            "Stop the NVIDIA App overlay, its container services and the FrameView telemetry SDK from running?\n\n"
                + "The graphics driver keeps working — games, displays and audio are untouched. "
                + "You lose the Alt+Z overlay, ShadowPlay recording and in-app driver updates until you restore."
                + extra
                + "\n\nUse Restore to put everything back.");
        if (!confirmed)
            return;

        SetBusy(true);
        await Task.Run(() => _nvidia.Apply());
        await ScanNvidiaAsync("Disabled — nothing left running");
        SetBusy(false);
    }

    private async void OnNvidiaRestoreClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await Task.Run(() => _nvidia.Restore());
        await ScanNvidiaAsync();
        SetBusy(false);
    }

    private async void OnNvidiaDisplayCheckChanged(object sender, RoutedEventArgs e)
    {
        _nvidia.IncludeDisplayContainer = NvidiaDisplayCheck.IsChecked == true;
        if (_nvidiaPending is null)
            return;

        SetBusy(true);
        await ScanNvidiaAsync();
        SetBusy(false);
    }

    private async Task ScanNvidiaAsync(string cleanText = "Nothing to disable — already stripped back")
    {
        if (!_nvidiaInstalled)
            return;

        NvidiaProcessList.ItemsSource = await Task.Run(() => NvidiaOptimizer.ScanProcesses());
        NvidiaProcessResults.Visibility = NvidiaProcessList.HasItems ? Visibility.Visible : Visibility.Collapsed;
        _nvidiaPending = await ToolRow.ScanAsync(
            () => _nvidia.Scan(), NvidiaStatusText, NvidiaList, NvidiaResults, cleanText, "disable");
        RefreshControls();
    }

    private void RefreshDeviceApps()
    {
        var enabled = DeviceMetadataService.IsAutoDownloadEnabled();
        DeviceAppsToggle.IsChecked = !enabled;
        DeviceAppsStatusText.Text = enabled
            ? "Allowed — Windows Update auto-installs companion apps for plugged-in devices"
            : "Blocked — companion apps won't be auto-installed";
    }

    private void OnDeviceAppsToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            DeviceMetadataService.SetAutoDownloadEnabled(DeviceAppsToggle.IsChecked != true);
        }
        catch
        {
        }

        RefreshDeviceApps();
    }

    private bool Confirm(string title, string message) =>
        MessageBox.Show(Window.GetWindow(this), message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            == MessageBoxResult.Yes;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshControls();
    }

    private void RefreshControls()
    {
        ScanRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        ScanButton.IsEnabled = !_busy;
        OneDriveRemoveButton.IsEnabled = !_busy && _oneDrivePending is null or > 0;
        CopilotRemoveButton.IsEnabled = !_busy && _copilotPending is null or > 0;
        EdgeRemoveButton.IsEnabled = !_busy && (_edgeInstalled || _edgePending is null or > 0);
        NvidiaDisableButton.IsEnabled = !_busy && _nvidiaInstalled && _nvidiaPending is null or > 0;
        NvidiaRestoreButton.IsEnabled = !_busy && _nvidiaInstalled && NvidiaOptimizer.HasBackup();
        NvidiaDisplayCheck.IsEnabled = !_busy && _nvidiaInstalled;
        DeviceAppsToggle.IsEnabled = !_busy;
    }
}

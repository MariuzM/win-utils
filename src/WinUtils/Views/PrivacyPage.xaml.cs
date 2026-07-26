using System.Windows;
using System.Windows.Controls;
using WinUtils.Controls;
using WinUtils.Services;

namespace WinUtils.Views;

public partial class PrivacyPage : UserControl
{
    private readonly TelemetryRemover _telemetry = new();
    private bool _busy;
    private int? _telemetryPending;

    public PrivacyPage()
    {
        InitializeComponent();
        RefreshSearch();
        RefreshControls();
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        _telemetryPending = await ToolRow.ScanAsync(
            () => _telemetry.Scan(), TelemetryStatusText, TelemetryList, TelemetryResults,
            "Telemetry is already off", "disable");
        RefreshSearch();
        SetBusy(false);
    }

    private async void OnTelemetryApplyClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await Task.Run(() => _telemetry.Apply());
        _telemetryPending = await ToolRow.ScanAsync(
            () => _telemetry.Scan(), TelemetryStatusText, TelemetryList, TelemetryResults,
            "Disabled — everything is off now", "disable");
        SetBusy(false);
    }

    private void RefreshSearch()
    {
        var enabled = SearchService.IsWebEnabled();
        WebToggle.IsChecked = enabled;
        SearchStatusText.Text = enabled
            ? "On — Search sends queries to Bing and shows highlights"
            : "Off — no web/Bing results, no search highlights";
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        try
        {
            SearchService.SetWebEnabled(WebToggle.IsChecked == true);
        }
        catch
        {
        }

        RefreshSearch();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshControls();
    }

    private void RefreshControls()
    {
        ScanRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        ScanButton.IsEnabled = !_busy;
        TelemetryApplyButton.IsEnabled = !_busy && _telemetryPending is null or > 0;
        WebToggle.IsEnabled = !_busy;
    }
}

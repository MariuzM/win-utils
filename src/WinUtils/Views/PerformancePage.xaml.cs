using System;
using System.Windows;
using System.Windows.Controls;
using WinUtils.Controls;
using WinUtils.Services;

namespace WinUtils.Views;

public partial class PerformancePage : UserControl
{
    private readonly GamingOptimizer _optimizer = new();
    private bool _busy;
    private int? _gamingPending;

    public PerformancePage()
    {
        InitializeComponent();
        RefreshPowerPlan();
        RefreshIndexing();
        RefreshControls();
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        var processes = await Task.Run(() => _optimizer.ScanProcesses());
        ProcessList.ItemsSource = processes;
        ProcessResults.Visibility = Visibility.Visible;
        _gamingPending = await ToolRow.ScanAsync(
            () => _optimizer.Scan(), GamingStatusText, GamingList, GamingResults,
            "Already optimized", "disable");
        RefreshPowerPlan();
        RefreshIndexing();
        SetBusy(false);
    }

    private async void OnGamingApplyClick(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await Task.Run(() => _optimizer.Apply());
        _gamingPending = await ToolRow.ScanAsync(
            () => _optimizer.Scan(), GamingStatusText, GamingList, GamingResults,
            "Optimized — re-scan after a reboot if anything remains", "disable");
        SetBusy(false);
    }

    private async void OnPowerPlanToggle(object sender, RoutedEventArgs e)
    {
        var enabled = PowerPlanToggle.IsChecked == true;
        SetBusy(true);
        try
        {
            await Task.Run(() => PowerPlanService.SetHighPerformance(enabled));
            RefreshPowerPlan();
        }
        catch (Exception ex)
        {
            PowerPlanStatusText.Text = $"Change failed — {ex.Message}";
        }
        SetBusy(false);
    }

    private void RefreshPowerPlan()
    {
        try
        {
            var high = PowerPlanService.IsHighPerformance();
            PowerPlanToggle.IsChecked = high;
            PowerPlanStatusText.Text = high
                ? "On — the High performance plan is active"
                : "Off — Windows is using another plan (usually Balanced)";
        }
        catch (Exception e)
        {
            PowerPlanStatusText.Text = $"Unable to read the active power plan — {e.Message}";
        }
    }

    private async void OnIndexingToggle(object sender, RoutedEventArgs e)
    {
        var disable = IndexingToggle.IsChecked == true;
        SetBusy(true);
        try
        {
            await Task.Run(() => SearchIndexService.SetEnabled(!disable));
            RefreshIndexing();
        }
        catch (Exception ex)
        {
            IndexingStatusText.Text = $"Change failed — {ex.Message}";
        }
        SetBusy(false);
    }

    private void RefreshIndexing()
    {
        try
        {
            var enabled = SearchIndexService.IsEnabled();
            IndexingToggle.IsChecked = !enabled;
            IndexingStatusText.Text = enabled
                ? "Indexing on — WSearch indexes files in the background"
                : "Indexing disabled — disk freed, but file and document search won't return results";
        }
        catch (Exception e)
        {
            IndexingStatusText.Text = $"Unable to read the service state — {e.Message}";
        }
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
        GamingApplyButton.IsEnabled = !_busy && _gamingPending is null or > 0;
        PowerPlanToggle.IsEnabled = !_busy;
        IndexingToggle.IsEnabled = !_busy;
    }
}

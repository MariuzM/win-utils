using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WinUtils.Services;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace WinUtils.Views;

public partial class RegistryPage : UserControl
{
    private readonly RegistryCleaner _cleaner = new();
    private readonly ObservableCollection<RegistryCleanupFinding> _items = new();
    private bool _busy;

    public RegistryPage()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _items;
        UpdateBackupState();
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        await ScanAsync(true);
    }

    private async Task<RegistryScanResult?> ScanAsync(bool showSummary)
    {
        SetBusy(true);
        if (showSummary)
            SummaryBar.IsOpen = false;

        try
        {
            var result = await Task.Run(_cleaner.Scan);
            Populate(result);

            if (showSummary)
            {
                if (result.Errors.Count > 0)
                {
                    SetSummary(
                        InfoBarSeverity.Error,
                        "Registry scan was incomplete",
                        $"Nothing can be cleaned until every safety check succeeds. {string.Join(" ", result.Errors.Take(3))}"
                    );
                }
                else if (result.Findings.Count == 0)
                {
                    SetSummary(
                        InfoBarSeverity.Success,
                        "No verified orphaned records",
                        $"Checked {result.CheckedEntries} launch registration(s). Ambiguous, active, protected, recent, removable, and network-backed records were left untouched."
                    );
                }
                else
                {
                    SetSummary(
                        InfoBarSeverity.Warning,
                        $"{result.Findings.Count} verified orphaned record(s)",
                        $"Checked {result.CheckedEntries} registration(s). Review the exact targets below; {result.ProtectedEntries} uncertain candidate(s) were protected automatically."
                    );
                }
            }

            return result;
        }
        catch (Exception e)
        {
            SetSummary(InfoBarSeverity.Error, "Registry scan failed", e.Message);
            CleanerCard.Status = "Scan failed";
            return null;
        }
        finally
        {
            SetBusy(false);
            UpdateSelection();
        }
    }

    private void Populate(RegistryScanResult result)
    {
        _items.Clear();
        if (result.Errors.Count == 0)
        {
            foreach (var finding in result.Findings)
                _items.Add(finding);
        }

        SelectAllCheck.IsChecked = _items.Count > 0;
        ListCard.Visibility = _items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CleanerCard.Status =
            _items.Count == 0
                ? result.Errors.Count > 0
                    ? "Scan incomplete · nothing can be cleaned"
                    : $"{result.CheckedEntries} checked · nothing safe to clean"
                : $"{_items.Count} verified item(s) · {result.CheckedEntries} checked";
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        var select = SelectAllCheck.IsChecked == true;
        foreach (var item in _items)
            item.IsSelected = select;
        UpdateSelection();
    }

    private void OnItemCheckClick(object sender, RoutedEventArgs e)
    {
        SelectAllCheck.IsChecked = _items.Count > 0 && _items.All(i => i.IsSelected);
        UpdateSelection();
    }

    private async void OnCleanClick(object sender, RoutedEventArgs e) => await CleanAsync();

    private async Task CleanAsync()
    {
        var selected = _items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
            return;

        var confirm = MessageBox.Show(
            Window.GetWindow(this),
            $"Back up and remove {selected.Count} verified orphaned registry record(s)?\n\n"
                + "The targets will be checked again immediately before cleanup. If any safety condition changed, that record will be skipped.",
            "Clean selected registry records",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning
        );
        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        try
        {
            var result = await Task.Run(() => _cleaner.Clean(selected));
            var scan = await Task.Run(_cleaner.Scan);
            Populate(scan);
            UpdateBackupState();

            if (scan.Errors.Count > 0)
            {
                SetSummary(
                    InfoBarSeverity.Error,
                    "Cleanup finished, but verification failed",
                    $"The registry could not be fully re-scanned. {string.Join(" ", scan.Errors.Take(3))}"
                );
            }
            else if (result.Errors.Count == 0 && result.RemovedCount > 0)
            {
                SetSummary(
                    InfoBarSeverity.Success,
                    $"{result.RemovedCount} registry record(s) removed",
                    result.SkippedCount > 0
                        ? $"{result.SkippedCount} changed or disappeared during revalidation and were safely skipped. Backup: {result.BackupPath}"
                        : $"The exact removed data was backed up first. Backup: {result.BackupPath}"
                );
            }
            else if (result.Errors.Count > 0)
            {
                SetSummary(
                    InfoBarSeverity.Error,
                    $"Removed {result.RemovedCount}; {result.Errors.Count} error(s)",
                    $"{string.Join(" ", result.Errors.Take(3))} No item was removed unless its backup completed first."
                );
            }
            else
            {
                SetSummary(
                    InfoBarSeverity.Warning,
                    "Nothing was removed",
                    $"All {result.SkippedCount} selected record(s) changed, disappeared, or no longer met every safety check."
                );
            }
        }
        catch (Exception e)
        {
            SetSummary(InfoBarSeverity.Error, "Registry cleanup failed", e.Message);
        }
        finally
        {
            SetBusy(false);
            UpdateSelection();
        }
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e) => await RestoreAsync();

    private async Task RestoreAsync()
    {
        var backup = _cleaner.GetLatestBackup();
        if (backup is null)
            return;

        var confirm = MessageBox.Show(
            Window.GetWindow(this),
            $"Restore {backup.ItemCount} item(s) from the latest cleanup backup?\n\n{backup.Path}\n\n"
                + "Any key or value that already exists will be left untouched to avoid overwriting newer data.",
            "Restore registry backup",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question
        );
        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        try
        {
            var result = await Task.Run(_cleaner.RestoreLatest);
            var scan = await Task.Run(_cleaner.Scan);
            Populate(scan);

            if (scan.Errors.Count > 0)
            {
                SetSummary(
                    InfoBarSeverity.Error,
                    "Restore finished, but verification failed",
                    $"The registry could not be fully re-scanned. {string.Join(" ", scan.Errors.Take(3))}"
                );
            }
            else if (result.Errors.Count == 0)
            {
                SetSummary(
                    InfoBarSeverity.Success,
                    $"{result.RestoredCount} registry item(s) restored",
                    result.SkippedCount > 0
                        ? $"{result.SkippedCount} existing item(s) were kept instead of being overwritten."
                        : $"Restored from {result.BackupPath}"
                );
            }
            else
            {
                SetSummary(
                    InfoBarSeverity.Error,
                    $"Restored {result.RestoredCount}; {result.Errors.Count} error(s)",
                    string.Join(" ", result.Errors.Take(3))
                );
            }
        }
        catch (Exception e)
        {
            SetSummary(InfoBarSeverity.Error, "Restore failed", e.Message);
        }
        finally
        {
            SetBusy(false);
            UpdateSelection();
        }
    }

    private void UpdateBackupState()
    {
        var backup = _cleaner.GetLatestBackup();
        RestoreButton.IsEnabled = backup is not null && !_busy;
        BackupText.Text = backup is null
            ? "No cleanup backup found."
            : $"Latest backup: {backup.CreatedAt:g} · {backup.ItemCount} item(s) · {Path.GetDirectoryName(backup.Path)}";
    }

    private void UpdateSelection()
    {
        var count = _items.Count(i => i.IsSelected);
        SelectedCountText.Text = _items.Count == 0 ? "" : $"{count} of {_items.Count} selected";
        CleanButton.Content = count > 0 ? $"Clean selected ({count})" : "Clean selected";
        CleanButton.IsEnabled = count > 0 && !_busy;
        UpdateBackupState();
    }

    private void SetSummary(InfoBarSeverity severity, string title, string message)
    {
        SummaryBar.Severity = severity;
        SummaryBar.Title = title;
        SummaryBar.Message = message;
        SummaryBar.IsOpen = true;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ScanButton.IsEnabled = !busy;
        SelectAllCheck.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy && _items.Any(i => i.IsSelected);
        RestoreButton.IsEnabled = !busy && _cleaner.GetLatestBackup() is not null;
    }
}

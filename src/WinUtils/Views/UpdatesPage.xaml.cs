using System.Windows;
using System.Windows.Controls;
using WinUtils.Services;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace WinUtils.Views;

public partial class UpdatesPage : UserControl
{
    private bool _busy;
    private WindowsUpdateStatus? _status;

    public UpdatesPage()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (!_busy && _status is null)
                await RefreshAsync();
        };
    }

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        if (!_busy)
            await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        SetBusy(true);
        try
        {
            _status = await Task.Run(WindowsUpdateService.Scan);
            StatusList.ItemsSource = _status.Checks;

            var modeName = _status.Mode switch
            {
                WindowsUpdateMode.Enabled => "enabled",
                WindowsUpdateMode.SecurityOnly => "security-only",
                WindowsUpdateMode.Disabled => "disabled",
                _ => "custom",
            };

            StatusCard.Status = _status.Failures > 0
                ? $"{_status.Checks.Count} checks · {_status.Deviations} not matching the {modeName} mode · {_status.Failures} failed"
                : _status.Deviations > 0
                    ? $"{_status.Checks.Count} checks · {_status.Deviations} not matching the {modeName} mode"
                    : $"{_status.Checks.Count} checks · everything matches the {modeName} mode";

            ModeCard.Status = _status.Summary;
        }
        catch (Exception ex)
        {
            ModeCard.Status = $"Status check failed — {ex.Message}";
            StatusCard.Status = "Status check failed";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnEnableClick(object sender, RoutedEventArgs e)
    {
        await ApplyAsync(
            "Restore Windows Update defaults?\n\n"
                + "All Windows Update group policies are removed, the update services are restored, any pause is cleared, "
                + "the update scheduled tasks are re-enabled and hosts-file blocks of update domains are removed.",
            MessageBoxImage.Question,
            WindowsUpdateService.EnableUpdates
        );
    }

    private async void OnSecurityClick(object sender, RoutedEventArgs e)
    {
        await ApplyAsync(
            "Switch to security updates only?\n\n"
                + "Windows Update is first restored to defaults, then feature upgrades are deferred for 365 days and driver "
                + "updates are excluded. Monthly quality/security updates keep installing automatically.",
            MessageBoxImage.Question,
            WindowsUpdateService.EnableSecurityOnly
        );
    }

    private async void OnDisableClick(object sender, RoutedEventArgs e)
    {
        await ApplyAsync(
            "Disable Windows Update completely?\n\n"
                + "This machine will stop receiving all updates, including security fixes. Automatic updates are disabled by "
                + "policy, the update services are stopped and disabled, and the update controls disappear from Settings.",
            MessageBoxImage.Warning,
            WindowsUpdateService.DisableUpdates
        );
    }

    private async Task ApplyAsync(string confirmText, MessageBoxImage image, Func<WindowsUpdateApplyResult> apply)
    {
        if (_busy)
            return;

        var confirm = MessageBox.Show(
            Window.GetWindow(this),
            confirmText,
            "Windows Update",
            MessageBoxButton.YesNo,
            image
        );
        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        try
        {
            var result = await Task.Run(apply);
            var message = string.Join(" ", result.Changes);
            if (result.Warnings.Count > 0)
                message += $"\n{string.Join(" ", result.Warnings)}";

            ApplyBar.Severity = result.Warnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            ApplyBar.Title = result.Warnings.Count > 0 ? "Applied with warnings" : "Applied";
            ApplyBar.Message = message;
            ApplyBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            ApplyBar.Severity = InfoBarSeverity.Error;
            ApplyBar.Title = "Change failed";
            ApplyBar.Message = ex.Message;
            ApplyBar.IsOpen = true;
        }
        finally
        {
            SetBusy(false);
        }

        await RefreshAsync();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ScanRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ScanButton.IsEnabled = !busy;
        UpdateModeButtons();
    }

    private void UpdateModeButtons()
    {
        var mode = _status?.Mode;
        SetModeButton(EnableButton, mode == WindowsUpdateMode.Enabled);
        SetModeButton(SecurityButton, mode == WindowsUpdateMode.SecurityOnly);
        SetModeButton(DisableButton, mode == WindowsUpdateMode.Disabled);
    }

    private void SetModeButton(Wpf.Ui.Controls.Button button, bool active)
    {
        button.Content = active ? "Active" : "Apply";
        button.IsEnabled = !_busy && !active;
    }
}

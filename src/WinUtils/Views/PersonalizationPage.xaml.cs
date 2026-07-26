using System.Windows.Controls;
using WinUtils.Controls;
using WinUtils.Services;

namespace WinUtils.Views;

public partial class PersonalizationPage : UserControl
{
    private readonly StartMenuTweaker _startMenu = new();
    private int? _startMenuPending;

    public PersonalizationPage()
    {
        InitializeComponent();

        RefreshDarkMode();
        RefreshTransparency();
        RefreshWindowBorders();
        RefreshWindowShadows();
        RefreshAnimations();
        RefreshThumbnails();
        RefreshIconCache();
        _ = ScanStartMenuAsync();
    }

    private async Task ScanStartMenuAsync()
    {
        StartMenuApplyButton.IsEnabled = false;
        _startMenuPending = await ToolRow.ScanAsync(
            () => _startMenu.Scan(), StartMenuStatusText, StartMenuList, StartMenuResults,
            "Already configured — More pins layout, Recommended hidden", "apply");
        if (_startMenuPending > 0)
            StartMenuStatusText.Text += " · applying restarts Explorer";
        StartMenuApplyButton.IsEnabled = _startMenuPending > 0;
    }

    private async void OnStartMenuApplyClick(object sender, System.Windows.RoutedEventArgs _)
    {
        StartMenuApplyButton.IsEnabled = false;
        StartMenuStatusText.Text = "Applying — Explorer will restart";

        try
        {
            await Task.Run(() => _startMenu.Apply());
        }
        catch (Exception e)
        {
            StartMenuStatusText.Text = $"Failed — {e.Message}";
            StartMenuApplyButton.IsEnabled = true;
            return;
        }

        await ScanStartMenuAsync();
    }

    private async void OnDarkModeToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = DarkModeToggle.IsChecked == true;
        DarkModeToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => ColorModeManager.SetDarkMode(enabled));
        }
        catch (Exception e)
        {
            DarkModeStatusText.Text = $"Failed — {e.Message}";
        }

        RefreshDarkMode();
    }

    private void RefreshDarkMode()
    {
        try
        {
            ColorModeState s = ColorModeManager.GetState();
            DarkModeToggle.IsChecked = s.Dark;
            DarkModeToggle.IsEnabled = true;
            DarkModeStatusText.Text = s.Mixed
                ? "Custom — Windows and applications use different modes"
                : s.Dark
                    ? "On — Windows and supported applications use dark mode"
                    : "Off — Windows and supported applications use light mode";
        }
        catch (Exception e)
        {
            DarkModeToggle.IsEnabled = false;
            DarkModeStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnTransparencyToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = TransparencyToggle.IsChecked == true;
        TransparencyToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => TransparencyManager.SetEnabled(enabled));
        }
        catch (Exception e)
        {
            TransparencyStatusText.Text = $"Failed — {e.Message}";
        }

        RefreshTransparency();
    }

    private void RefreshTransparency()
    {
        try
        {
            bool enabled = TransparencyManager.IsEnabled();
            TransparencyToggle.IsChecked = enabled;
            TransparencyToggle.IsEnabled = true;
            TransparencyStatusText.Text = enabled
                ? "On — translucent surfaces use the frosted glass look"
                : "Off — surfaces are drawn with solid colors";
        }
        catch (Exception e)
        {
            TransparencyToggle.IsEnabled = false;
            TransparencyStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnWindowBordersToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = WindowBordersToggle.IsChecked == true;
        WindowBordersToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => WindowBorderManager.SetEnabled(enabled));
        }
        catch (Exception e)
        {
            WindowBordersStatusText.Text = $"Failed — {e.Message}";
            WindowBordersToggle.IsChecked = WindowBorderManager.GetState().Enabled;
            WindowBordersToggle.IsEnabled = true;
            return;
        }

        RefreshWindowBorders();
    }

    private void RefreshWindowBorders()
    {
        try
        {
            WindowBorderState s = WindowBorderManager.GetState();
            WindowBordersToggle.IsChecked = s.Enabled;
            WindowBordersToggle.IsEnabled = s.Supported && (s.HelperAvailable || s.Enabled);

            WindowBordersStatusText.Text = !s.Supported
                ? "Unavailable — requires Windows 11"
                : s.Enabled && s.Running
                    ? "On — helper running and registered for sign-in"
                    : s.Enabled
                        ? "On — helper will start at the next sign-in"
                        : !s.HelperAvailable
                            ? $"Unavailable — {WindowBorderProtocol.Protocol.HelperFileName} is missing"
                            : "Off — Windows draws the default borders";
        }
        catch (Exception e)
        {
            WindowBordersToggle.IsEnabled = false;
            WindowBordersStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnWindowShadowsToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = WindowShadowsToggle.IsChecked == true;
        WindowShadowsToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => WindowShadowManager.SetEnabled(enabled));
        }
        catch (Exception e)
        {
            WindowShadowsStatusText.Text = $"Failed — {e.Message}";
        }

        RefreshWindowShadows();
    }

    private void RefreshWindowShadows()
    {
        try
        {
            bool enabled = WindowShadowManager.IsEnabled();
            WindowShadowsToggle.IsChecked = enabled;
            WindowShadowsToggle.IsEnabled = true;
            WindowShadowsStatusText.Text = enabled
                ? "On — windows cast a drop shadow"
                : "Off — no shadows outline the window edges";
        }
        catch (Exception e)
        {
            WindowShadowsToggle.IsEnabled = false;
            WindowShadowsStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnAnimationsToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = AnimationsToggle.IsChecked == true;
        AnimationsToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => AnimationManager.SetEnabled(enabled));
        }
        catch (Exception e)
        {
            AnimationsStatusText.Text = $"Failed — {e.Message}";
        }

        RefreshAnimations();
    }

    private void RefreshAnimations()
    {
        try
        {
            bool enabled = AnimationManager.IsEnabled();
            AnimationsToggle.IsChecked = enabled;
            AnimationsToggle.IsEnabled = true;
            AnimationsStatusText.Text = enabled
                ? "On — windows and menus animate"
                : "Off — windows and menus snap instantly";
        }
        catch (Exception e)
        {
            AnimationsToggle.IsEnabled = false;
            AnimationsStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnThumbnailsToggle(object sender, System.Windows.RoutedEventArgs _)
    {
        bool enabled = ThumbnailsToggle.IsChecked == true;
        ThumbnailsToggle.IsEnabled = false;

        try
        {
            await Task.Run(() => ThumbnailManager.SetEnabled(enabled));
        }
        catch (Exception e)
        {
            ThumbnailsStatusText.Text = $"Failed — {e.Message}";
        }

        RefreshThumbnails();
    }

    private void RefreshThumbnails()
    {
        try
        {
            bool enabled = ThumbnailManager.IsEnabled();
            ThumbnailsToggle.IsChecked = enabled;
            ThumbnailsToggle.IsEnabled = true;
            ThumbnailsStatusText.Text = enabled
                ? "On — pictures and documents preview their contents"
                : "Off — Explorer draws the file type icon instead of a preview";
        }
        catch (Exception e)
        {
            ThumbnailsToggle.IsEnabled = false;
            ThumbnailsStatusText.Text = $"Failed — {e.Message}";
        }
    }

    private async void OnIconCacheRebuildClick(object sender, System.Windows.RoutedEventArgs _)
    {
        IconCacheRebuildButton.IsEnabled = false;
        IconCacheStatusText.Text = "Rebuilding — Explorer will restart";

        IconCacheResult result;

        try
        {
            result = await Task.Run(() => IconCacheService.Rebuild());
        }
        catch (Exception e)
        {
            IconCacheStatusText.Text = $"Failed — {e.Message}";
            IconCacheRebuildButton.IsEnabled = true;
            return;
        }

        IconCacheStatusText.Text = result.Skipped > 0
            ? $"Cleared {result.Deleted} of {result.Deleted + result.Skipped} files ({result.Size}) — {result.Skipped} still locked"
            : $"Cleared {result.Deleted} {(result.Deleted == 1 ? "file" : "files")} ({result.Size}) — Explorer restarted";

        IconCacheRebuildButton.IsEnabled = true;
    }

    private void RefreshIconCache()
    {
        try
        {
            IconCacheState s = IconCacheService.Scan();
            IconCacheRebuildButton.IsEnabled = true;
            IconCacheStatusText.Text = s.Files == 0
                ? "No cache files yet — Explorer rebuilds them as icons are drawn"
                : $"{s.Files} cache {(s.Files == 1 ? "file" : "files")} · {s.Size} — rebuilding restarts Explorer";
        }
        catch (Exception e)
        {
            IconCacheRebuildButton.IsEnabled = false;
            IconCacheStatusText.Text = $"Failed — {e.Message}";
        }
    }
}

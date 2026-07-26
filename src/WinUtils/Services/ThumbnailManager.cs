using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinUtils.Services;

// Explorer's "Always show icons, never thumbnails" option, which the "Adjust for best
// performance" preset also turns on. With it set, a picture no longer previews itself
// and falls back to the icon registered for its file type — so a stale or broken type
// icon shows up as a blank tile instead of the photo.
public static class ThumbnailManager
{
    private const string Advanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string IconsOnlyValue = "IconsOnly";
    private const uint ShellChangeAssociations = 0x08000000;
    private const uint ShellChangeIdList = 0x0000;

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(Advanced, false);

        // Absent means the default, which is thumbnails on.
        return key?.GetValue(IconsOnlyValue) is not int iconsOnly || iconsOnly == 0;
    }

    public static void SetEnabled(bool enabled)
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Advanced, true))
            key.SetValue(IconsOnlyValue, enabled ? 0 : 1, RegistryValueKind.DWord);

        SHChangeNotify(ShellChangeAssociations, ShellChangeIdList, 0, 0);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);
}

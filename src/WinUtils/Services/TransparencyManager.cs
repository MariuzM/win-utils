using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinUtils.Services;

public static class TransparencyManager
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string TransparencyValue = "EnableTransparency";
    private const uint WindowMessageSettingChange = 0x001A;
    private const uint SendMessageAbortIfHung = 0x0002;
    private static readonly nint BroadcastWindow = new(0xFFFF);

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, false);
        return key?.GetValue(TransparencyValue) is not int value || value != 0;
    }

    public static void SetEnabled(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(PersonalizeKey, true);
        key.SetValue(TransparencyValue, enabled ? 1 : 0, RegistryValueKind.DWord);

        SendMessageTimeout(
            BroadcastWindow,
            WindowMessageSettingChange,
            0,
            "ImmersiveColorSet",
            SendMessageAbortIfHung,
            100,
            out _
        );
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SendMessageTimeout(
        nint window,
        uint message,
        nuint wParam,
        string lParam,
        uint flags,
        uint timeout,
        out nuint result
    );
}

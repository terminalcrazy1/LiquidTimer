using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace LiquidTimer.Desktop;

/// <summary>
/// Native Windows theming: DWM Mica backdrop (DWMWA_SYSTEMBACKDROP_TYPE=2) and immersive
/// dark-mode caption synced with the system light/dark preference. Falls back to a solid
/// theme background when the OS/attribute call is unsupported.
/// </summary>
public static class Theming
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static bool IsDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Applies DWM attributes. Returns true when Mica was accepted; false means caller should use solid background.</summary>
    public static bool Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }
        ApplyDarkMode(hwnd);
        var corner = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
        var backdrop = DwmsbtMainWindow;
        var backdropResult = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
        return backdropResult == 0;
    }

    public static void ApplyDarkModeTo(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            ApplyDarkMode(hwnd);
        }
    }

    private static void ApplyDarkMode(IntPtr hwnd)
    {
        var dark = IsDarkMode() ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }
}

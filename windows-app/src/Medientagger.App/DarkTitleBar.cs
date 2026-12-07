using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Medientagger.App;

/// <summary>
/// Windows 10 keeps the title bar light even when the Fluent theme is dark. This asks the window manager for a dark
/// title bar whenever Windows apps use the dark theme (and switches back when the user changes the setting).
/// </summary>
internal static class DarkTitleBar
{
    private const int DwmUseImmersiveDarkMode = 20;       // Windows 10 20H1+ and Windows 11
    private const int DwmUseImmersiveDarkModeOld = 19;    // Windows 10 1809-1909

    public static void Attach(Window window)
    {
        window.SourceInitialized += (_, _) => Apply(window);
        void OnChanged(object? s, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General)
            {
                window.Dispatcher.BeginInvoke(() => Apply(window));
            }
        }
        SystemEvents.UserPreferenceChanged += OnChanged;
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnChanged;
    }

    private static bool AppsUseDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
    }

    private static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        var dark = AppsUseDarkTheme() ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkModeOld, ref dark, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // dwmapi.dll is no KnownDLL
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

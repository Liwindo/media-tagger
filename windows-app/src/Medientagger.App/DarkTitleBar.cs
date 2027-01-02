using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace Medientagger.App;

/// <summary>
/// The window is always dark (Fluent dark theme with the app's palette), but Windows draws the title bar after its own
/// setting for apps. This asks the window manager for a dark title bar - except in the high-contrast mode of Windows,
/// where the system colours apply - and follows a switch of that mode while the program runs.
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
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Accessibility)
            {
                window.Dispatcher.BeginInvoke(() => Apply(window));
            }
        }
        SystemEvents.UserPreferenceChanged += OnChanged;
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnChanged;
    }

    /// <summary>Dark unless Windows shows its high-contrast colours.</summary>
    internal static bool UseDark(bool highContrast) => !highContrast;

    private static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        var dark = UseDark(SystemParameters.HighContrast) ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkModeOld, ref dark, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // dwmapi.dll is no KnownDLL
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

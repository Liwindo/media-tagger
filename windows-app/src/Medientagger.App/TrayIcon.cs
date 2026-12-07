using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using Medientagger.Core.Texts;
using Forms = System.Windows.Forms;

namespace Medientagger.App;

/// <summary>
/// Icon in the Windows notification area. Left click opens the window; right click shows a (Fluent-styled WPF) menu
/// with "Open" and "Exit". Must be created and used on the UI thread.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _image;
    private readonly ContextMenu _menu;
    private readonly MenuItem _openItem;
    private readonly MenuItem _exitItem;

    public TrayIcon(Action open, Action exit)
    {
        using (var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/medientagger.ico")).Stream)
        {
            _image = new System.Drawing.Icon(s, Forms.SystemInformation.SmallIconSize);
        }
        _icon = new Forms.NotifyIcon { Icon = _image };

        _openItem = new MenuItem { FontWeight = FontWeights.SemiBold };
        _openItem.Click += (_, _) => open();
        _exitItem = new MenuItem();
        _exitItem.Click += (_, _) => exit();
        UpdateTexts();
        _menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        _menu.Items.Add(_openItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(_exitItem);
        // A popup from a background app only closes on outside clicks if it owns the foreground.
        _menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(_menu) is HwndSource src)
            {
                SetForegroundWindow(src.Handle);
            }
        };

        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                open();
            }
            else if (e.Button == Forms.MouseButtons.Right)
            {
                _menu.IsOpen = true;
            }
        };
        _icon.Visible = true;
    }

    /// <summary>Menu texts in the current UI language (again after a language change).</summary>
    public void UpdateTexts()
    {
        _openItem.Header = Strings.Tray_Open;
        _exitItem.Header = Strings.Tray_Exit;
        _icon.Text = Tooltip;
    }

    /// <summary>The tooltip of the icon: the app name.</summary>
    internal static string Tooltip =>
        Strings.App_Name;

    /// <summary>Tooltip (Windows limit: 127 characters).</summary>
    public void SetText(string text) => _icon.Text = text.Length > 127 ? text[..127] : text;

    public void Dispose()
    {
        _menu.IsOpen = false;
        _icon.Visible = false; // removes the icon at once instead of leaving a ghost until mouse-over
        _icon.Dispose();
        _image.Dispose();
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}

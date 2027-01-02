using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using Medientagger.Core;

namespace Medientagger.App;

/// <summary>
/// The Nextcloud server and the local Ollama at the bottom of the side bar, as the session last checked them
/// (<see cref="ConnectionState"/>). The view "Simple" shows a line only while it needs the user. A click opens the
/// place that helps: the settings at the card of the account (the token's card without or with a rejected token), the
/// log for settings that cannot be read, the card of Ollama.
/// </summary>
public partial class SidebarStatus : UserControl
{
    private AppSession? _session;
    private Action<string>? _navigate;

    public SidebarStatus()
    {
        InitializeComponent();
    }

    public void Attach(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        session.Connections.Changed += Show;
        session.ViewChanged += Show;
        Show();
    }

    public void Detach()
    {
        if (_session is not { } session)
        {
            return;
        }
        session.Connections.Changed -= Show;
        session.ViewChanged -= Show;
    }

    /// <summary>Whether a line shows in this view: "Simple" keeps only what needs the user.</summary>
    internal static bool Shown(ConnectionTone tone, AppView view) => view != AppView.Simple || tone == ConnectionTone.Failed;

    // the place the line names (token card, log), else the account card
    private void Nextcloud_Click(object sender, RoutedEventArgs e) =>
        _navigate?.Invoke(_session?.Connections.Server.Target is { Length: > 0 } target ? target : "setup#account");

    private void Ollama_Click(object sender, RoutedEventArgs e) => _navigate?.Invoke("setup#ollama");

    internal void Show()
    {
        if (_session is not { } session)
        {
            return;
        }
        var view = session.View;
        var nextcloud = ShowLine(NextcloudLine, NextcloudDot, NextcloudText, session.Connections.Server, view);
        var ollama = ShowLine(OllamaLine, OllamaDot, OllamaText, session.Connections.Ollama, view);
        Visibility = nextcloud || ollama ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool ShowLine(Button line, Ellipse dot, TextBlock text, ConnectionStatus status, AppView view)
    {
        var shown = Shown(status.Tone, view);
        line.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        text.Text = status.Text;
        dot.SetResourceReference(Shape.FillProperty, status.Tone switch
        {
            ConnectionTone.Ok => "SystemFillColorSuccessBrush",
            ConnectionTone.Checking => "SystemFillColorCautionBrush",
            _ => "SystemFillColorCriticalBrush",
        });
        AutomationProperties.SetName(line, status.Text);
        AutomationProperties.SetHelpText(line, status.Detail);
        line.ToolTip = status.Detail.Length > 0 ? status.Detail : null;
        return shown;
    }
}

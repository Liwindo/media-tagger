using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The page "Help": the way through the app in five steps (the overview has the next step), the guide and the page for
/// reporting a problem on GitHub in the browser, the way to the log, and the privacy notice. Nothing opens without a click.
/// </summary>
public partial class HelpPage : UserControl, IPage
{
    /// <summary>The guide: the project page on GitHub from its part "First steps" (fixed https address).</summary>
    internal const string GuidePage = "https://github.com/Liwindo/media-tagger#first-steps";

    /// <summary>Where a problem is reported: the issues of the project on GitHub (fixed https address).</summary>
    internal const string ProblemPage = "https://github.com/Liwindo/media-tagger/issues";

    private readonly AppSession _session;
    private readonly Action<string> _navigate;

    public HelpPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
    }

    /// <summary>Where "Open privacy notice" leads; tests point it at a missing file.</summary>
    internal string PrivacyFile { get; set; } = SetupPage.DefaultPrivacyFile;

    public void OnShown()
    {
    }

    private void ToOverview_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private void ToDiagnostics_Click(object sender, RoutedEventArgs e) => _navigate("diagnostics");

    private void Guide_Click(object sender, RoutedEventArgs e) => Open(GuidePage, "Guide");

    private void Problem_Click(object sender, RoutedEventArgs e) => Open(ProblemPage, "Page for problem reports");

    /// <summary>Opens a fixed page in the browser; when Windows cannot start it, the box shows the address to open by hand.</summary>
    private void Open(string page, string what)
    {
        try
        {
            SetupPage.StartProcess(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
            _session.Log.Info("Help", what + " opened in the browser");
            StatusBox.Show(GuideBox, GuideStatus, "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _session.Log.Warn("Help", what + " not opened: " + ex.Message);
            StatusBox.Show(GuideBox, GuideStatus, L10n.Format(Strings.Help_OpenFailed, page));
        }
    }

    private void Privacy_Click(object sender, RoutedEventArgs e) =>
        StatusBox.Show(PrivacyBox, PrivacyStatus, SetupPage.OpenPrivacyNotice(PrivacyFile, _session.Log, "Help") ?? "");
}

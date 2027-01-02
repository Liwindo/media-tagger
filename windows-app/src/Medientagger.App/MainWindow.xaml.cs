using System.Windows;
using System.Windows.Controls;
using Medientagger.App.Pages;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>A page that wants to refresh its data whenever it is shown.</summary>
public interface IPage
{
    void OnShown();

    /// <summary>
    /// Ollama has started and its models are read, while this page is open: the page refreshes only what depends on
    /// Ollama or the models. It comes without the user's doing, so nothing typed or chosen on the page may change. A page
    /// that shows nothing of Ollama leaves it empty.
    /// </summary>
    void OnOllamaReady()
    {
    }

    /// <summary>The window is replaced (language change): stop listening to the session's events.</summary>
    void Detach()
    {
    }

    /// <summary>
    /// A button of another page leads to a place on this page (target "page#section", e.g. "setup#updates") instead of
    /// wherever the page was scrolled last or in its other mode. Called after
    /// <see cref="OnShown"/>; unknown sections are ignored.
    /// </summary>
    void ShowSection(string section)
    {
    }
}

public partial class MainWindow : Window
{
    private readonly AppSession _session;
    private readonly Dictionary<RadioButton, Func<UserControl>> _factories;
    private readonly Dictionary<RadioButton, UserControl> _pages = [];

    /// <param name="startPage">Navigation target shown first (see <see cref="Navigate"/>); null = overview.</param>
    public MainWindow(AppSession session, string? startPage = null)
    {
        _session = session;
        InitializeComponent();
        DarkTitleBar.Attach(this);
        SupportLink.Visibility = _session.SponsorPage is null ? Visibility.Collapsed : Visibility.Visible;
        SetGroupHeading(PhotosGroup, GroupPhotos, Strings.Main_Group_Photos);
        SetGroupHeading(AiGroup, GroupAi, Strings.Main_Group_Ai);
        _factories = new()
        {
            [NavOverview] = () => new OverviewPage(_session, Navigate),
            [NavFolders] = () => new FoldersPage(_session, Navigate),
            [NavAnalysis] = () => new AnalysisPage(_session, Navigate),
            [NavReview] = () => new ReviewPage(_session, Navigate),
            [NavApprovals] = () => new ApprovalsPage(_session, Navigate),
            [NavTerms] = () => new TermListPage(_session, Navigate),
            [NavFiles] = () => new FilesPage(_session, Navigate),
            [NavDiagnose] = () => new DiagnosePage(_session, Navigate),
            [NavSetup] = () => new SetupPage(_session, Navigate),
            [NavHelp] = () => new HelpPage(_session, Navigate),
            [NavWizard] = () => new WizardPage(_session, Navigate),
        };
        _session.ViewChanged += OnViewChanged;
        _session.Log.ProblemWritten += OnProblemWritten;
        RunProgressBox.Attach(_session, Navigate);
        ConnectionsBox.Attach(_session, Navigate);
        Loaded += async (_, _) =>
        {
            Navigate(startPage ?? "overview");
            await CheckProblemsAsync();
        };
    }

    /// <summary>The log has a warning or an error the page "Diagnostics" was not opened for since.</summary>
    internal bool NewProblem { get; private set; }

    /// <summary>
    /// The navigation entries of the view in effect. "Simple" hides "Approvals", "Term list" and "Diagnostics", but an entry shows
    /// while its page is open (a link led there), and "Diagnostics" also while the log has something new.
    /// </summary>
    internal void ShowNavigation()
    {
        var simple = _session.View == AppView.Simple;
        NavApprovals.Visibility = !simple || NavApprovals.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NavTerms.Visibility = !simple || NavTerms.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NavDiagnose.Visibility = !simple || NavDiagnose.IsChecked == true || NewProblem ? Visibility.Visible : Visibility.Collapsed;
        ShowGroup(PhotosGroup, NavFolders, NavFiles, NavTerms);
        ShowGroup(AiGroup, NavAnalysis, NavReview, NavApprovals);
    }

    /// <summary>A group of the side bar: its heading shown in capitals; screen readers read the plain word, for the heading
    /// and as the name of the group.</summary>
    private static void SetGroupHeading(GroupBox group, TextBlock heading, string text)
    {
        heading.Text = text.ToUpper(System.Globalization.CultureInfo.CurrentUICulture);
        System.Windows.Automation.AutomationProperties.SetName(heading, text);
        System.Windows.Automation.AutomationProperties.SetName(group, text);
    }

    /// <summary>A group shows while at least one of its entries does.</summary>
    private static void ShowGroup(GroupBox group, params RadioButton[] entries) =>
        group.Visibility = entries.Any(e => e.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;

    private void OnViewChanged()
    {
        ShowNavigation();
        (PageHost.Content as IPage)?.OnShown(); // the open page shows what the view shows
        _ = CheckProblemsAsync();
    }

    /// <summary>Raised by the log on the writing thread.</summary>
    private void OnProblemWritten(DateTimeOffset at) => Dispatcher.BeginInvoke(() =>
    {
        NewProblem = true;
        ShowNavigation();
    });

    /// <summary>"Simple": reads whether the log has a warning or error since the last visit of "Diagnostics".</summary>
    internal async Task CheckProblemsAsync()
    {
        if (_session.View == AppView.Simple && !NewProblem)
        {
            var since = _session.Settings.DiagnoseSeenAt;
            var log = _session.Log;
            var found = await Task.Run(() => log.HasProblemSince(since));
            // meanwhile a new problem (keeps it) or a visit of the page (the result is old)
            NewProblem |= found && _session.Settings.DiagnoseSeenAt == since;
        }
        ShowNavigation();
    }

    /// <summary>The page "Diagnostics" was opened: what the log holds now has been seen.</summary>
    private void NoteDiagnoseSeen()
    {
        NewProblem = false;
        _session.Settings.DiagnoseSeenAt = DateTimeOffset.Now;
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Info("App", "Last visit of the diagnostics page not saved: " + ex.Message); // not a warning: that would count as new
        }
    }

    /// <summary>Navigation target names used by pages ("folders", "analysis", ...), optionally with a place on the page
    /// ("setup#updates", see <see cref="IPage.ShowSection"/>).</summary>
    public void Navigate(string target)
    {
        var (name, section) = SplitTarget(target);
        var button = name switch
        {
            "folders" => NavFolders,
            "analysis" => NavAnalysis,
            "review" => NavReview,
            "approvals" => NavApprovals,
            "terms" => NavTerms,
            "files" => NavFiles,
            "diagnostics" => NavDiagnose,
            "setup" => NavSetup,
            "help" => NavHelp,
            "wizard" => NavWizard,
            _ => NavOverview,
        };
        if (button.IsChecked == true && _pages.TryGetValue(button, out var shown))
        {
            (shown as IPage)?.OnShown(); // already there (e.g. the assistant opened again from itself): refresh
        }
        else
        {
            button.IsChecked = true;
        }
        if (section is not null && _pages.TryGetValue(button, out var page))
        {
            (page as IPage)?.ShowSection(section);
        }
    }

    /// <summary>
    /// "Support": opens the donation page in the browser with this one click; the window stays where it is. Only when
    /// Windows cannot start the browser does it lead to the card "About", which then shows the address to open by hand.
    /// </summary>
    private void Support_Click(object sender, RoutedEventArgs e)
    {
        if (_session.SponsorPage is not { } page)
        {
            return; // the entry is hidden then
        }
        if (AboutCard.OpenDonationPage(page, _session.Log, "App"))
        {
            return;
        }
        Navigate("setup#about");
        (PageHost.Content as SetupPage)?.AboutCard.ShowSupportFailed(page); // after the page has filled the card
    }

    /// <summary>"setup#updates" → ("setup", "updates"); without "#" no section.</summary>
    public static (string Page, string? Section) SplitTarget(string target)
    {
        var hash = target.IndexOf('#', StringComparison.Ordinal);
        return hash < 0 ? (target, null) : (target[..hash], target[(hash + 1)..]);
    }

    /// <summary>The navigation target of the page shown now (to show the same page after a rebuild).</summary>
    public string CurrentTarget =>
        NavFolders.IsChecked == true ? "folders"
        : NavAnalysis.IsChecked == true ? "analysis"
        : NavReview.IsChecked == true ? "review"
        : NavApprovals.IsChecked == true ? "approvals"
        : NavTerms.IsChecked == true ? "terms"
        : NavFiles.IsChecked == true ? "files"
        : NavDiagnose.IsChecked == true ? "diagnostics"
        : NavSetup.IsChecked == true ? "setup"
        : NavHelp.IsChecked == true ? "help"
        : NavWizard.IsChecked == true ? "wizard"
        : "overview";

    /// <summary>This window is being replaced: no page may keep listening to the session.</summary>
    public void Detach()
    {
        _session.ViewChanged -= OnViewChanged;
        _session.Log.ProblemWritten -= OnProblemWritten;
        RunProgressBox.Detach();
        ConnectionsBox.Detach();
        foreach (var page in _pages.Values.OfType<IPage>())
        {
            page.Detach();
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb)
        {
            return;
        }
        if (!_pages.TryGetValue(rb, out var page))
        {
            page = _factories[rb]();
            _pages[rb] = page;
        }
        _ = _session.Runs.RefreshFullAsync(); // what was done on the page before (a review, a setting) may change the full run
        _ = _session.Connections.RefreshAsync(); // the server at most every few minutes, Ollama each time
        if (rb == NavDiagnose)
        {
            NoteDiagnoseSeen();
        }
        ShowNavigation(); // an entry the view hides shows while its page is open
        PageHost.Content = page;
        (page as IPage)?.OnShown();
    }

    /// <summary>Started by the app right after creating the window - also when it stays hidden in the notification area.</summary>
    public async Task StartOllamaAsync()
    {
        if (_session.Ollama is null)
        {
            return;
        }
        if (await _session.EnsureOllamaAsync(beforeRun: false) is OllamaStart.AlreadyRunning or OllamaStart.Started)
        {
            await _session.TryReadModelsAsync(); // the pages' pipeline version with the digests of this Ollama
        }
        NotifyOllamaReady(PageHost.Content);
        await _session.Connections.RefreshAsync(); // the side bar: the result of the check, the models of this Ollama
    }

    /// <summary>The open page after the Ollama start: only its parts that depend on Ollama (e.g. the analysis page's Ollama
    /// state), never a full reload - the user may be typing there.</summary>
    internal static void NotifyOllamaReady(object? page) => (page as IPage)?.OnOllamaReady();

}

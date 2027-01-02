using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

public partial class SetupPage : UserControl, IPage, IInstallView
{
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private readonly Autostart? _autostart;
    private bool _loading;
    private bool _updating; // an installation (Ollama or Medientagger) runs from this page
    private Action? _cancelUpdate;

    public SetupPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        BuildTabs();
        TextLink.Show(AnalysisText, Strings.Setup_AnalysisText, Strings.Common_ToTerms, "terms", navigate, "AnalysisTextLink");
        LanguagePanel.TagLanguageSaved += () => AnalysisPanel.Show(_session);
        TokenPanel.TokenChanged += () => LanguagePanel.Show(_session); // the "like my account" entry may know the language now
        ExpertPanel.ModelsSaved += ShowModels; // the models in effect
        var exe = Environment.ProcessPath;
        try
        {
            _autostart = exe is null ? null : new Autostart(new CurrentUserRunKey(), exe);
        }
        catch (ArgumentException)
        {
            _autostart = null;
        }
        session.Background.Checked += ShowNewPhotosStatus;
        session.UpdatesChanged += ShowUpdates;
    }


    /// <summary>The window is rebuilt (language change): no updates for the old page.</summary>
    public void Detach()
    {
        _session.Background.Checked -= ShowNewPhotosStatus;
        _session.UpdatesChanged -= ShowUpdates;
        _cancelUpdate?.Invoke();
    }

    private void ShowModels()
    {
        var o = _session.Context?.Config.Ollama;
        ProposeModel.Text = o?.ProposeModel ?? "–";
        VerifyModel.Text = o?.VerifyModel ?? "–";
    }

    private void Wizard_Click(object sender, RoutedEventArgs e) => _navigate("wizard");

    private void BackToWizard_Click(object sender, RoutedEventArgs e) => _navigate("wizard");

    /// <summary>
    /// A button elsewhere leads here (not to where the page was scrolled last): "places" - the
    /// assistant's "Change storage locations", with the way back above the card; "updates" - the overview's hint of a
    /// new version; "about" - the sidebar entry "Support" when the browser did not start; "account", "ollama" - the side
    /// bar's lines of the connections. The card's tab is chosen and the card put at the top of the view once the page is
    /// laid out (the last card of a tab as far up as the page scrolls).
    /// </summary>
    public void ShowSection(string section)
    {
        FrameworkElement? target = section switch
        {
            "places" => _session.WizardReturn == "setup" ? WizardBox : PlacesCard,
            "account" => AccountCard, // the side bar's line of the Nextcloud server
            "token" => TokenCard, // the diagnostics' check that stopped for want of a token
            "ollama" => OllamaCard, // the side bar's line of Ollama
            "updates" => UpdatesCard,
            "analysis" => AnalysisCard, // the overview's hint on names on every image type
            "formats" => FormatsCard, // the folders page's note on the formats that count
            "about" => AboutCard, // the sidebar entry "Support"
            _ => null,
        };
        if (target is null)
        {
            return;
        }
        var card = Cards.FirstOrDefault(c => c.Section == section);
        SelectTab(card.Tab);
        if (card.Card is Border b && b.Visibility != Visibility.Visible)
        {
            RevealHidden(b); // a link leads to a card the view hides: shown until the page or a tab is shown again
        }
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => ScrollToTop(target));
    }

    /// <summary>Sections of the cards the view "Simple" hides.</summary>
    internal static readonly IReadOnlySet<string> HiddenInSimple = new HashSet<string>(StringComparer.Ordinal) { "ollama", "analysis", "formats", "places" };

    /// <summary>The line in a card that a link opened although the view hides it; null while none is shown.</summary>
    internal TextBlock? ShownByLinkNote { get; private set; }

    internal const string TabGeneral = "general";
    internal const string TabNextcloud = "nextcloud";
    internal const string TabAnalysis = "analysis";
    internal const string TabAbout = "about";

    /// <summary>The tabs of the page in their order: name, title.</summary>
    internal static IReadOnlyList<(string Tab, string Title)> Tabs =>
    [
        (TabGeneral, Strings.Setup_TabGeneral),
        (TabNextcloud, Strings.Setup_TabNextcloud),
        (TabAnalysis, Strings.Setup_TabAnalysis),
        (TabAbout, Strings.Setup_TabAbout),
    ];

    /// <summary>The cards of the page with their tab, in the order the page shows them.</summary>
    internal IReadOnlyList<(string Section, string Tab, FrameworkElement Card)> Cards =>
    [
        ("view", TabGeneral, ViewCard),
        ("language", TabGeneral, LanguageCard),
        ("start", TabGeneral, StartCard),
        ("updates", TabGeneral, UpdatesCard),
        ("wizard", TabGeneral, WizardCard),
        ("account", TabNextcloud, AccountCard),
        ("token", TabNextcloud, TokenCard),
        ("remove", TabNextcloud, RemoveCard),
        ("newphotos", TabAnalysis, NewPhotosCard),
        ("ollama", TabAnalysis, OllamaCard),
        ("analysis", TabAnalysis, AnalysisCard),
        ("formats", TabAnalysis, FormatsCard),
        ("places", TabAnalysis, PlacesCard),
        ("about", TabAbout, AboutCard),
    ];

    private readonly Dictionary<string, PageTab> _tabButtons = new(StringComparer.Ordinal);
    private bool _selecting;

    /// <summary>The tab shown (kept by the session until the program ends).</summary>
    internal string Tab => _session.SetupTab;

    /// <summary>The tab buttons by tab name.</summary>
    internal IReadOnlyDictionary<string, PageTab> TabButtons => _tabButtons;

    /// <summary>One button per tab above the cards: a click shows that tab's cards from the top (also a click on the tab
    /// shown).</summary>
    private void BuildTabs()
    {
        foreach (var (tab, title) in Tabs)
        {
            var button = new PageTab { Content = title, Style = (Style)FindResource("PageTab") };
            AutomationProperties.SetAutomationId(button, "Tab_" + tab);
            button.Checked += (_, _) =>
            {
                if (!_selecting)
                {
                    SelectTab(tab);
                    PageScroll.ScrollToVerticalOffset(0);
                }
            };
            button.Click += (_, _) => PageScroll.ScrollToVerticalOffset(0);
            _tabButtons[tab] = button;
            TabBar.Children.Add(button);
        }
        if (Tabs.All(t => t.Tab != _session.SetupTab))
        {
            _session.SetupTab = TabGeneral;
        }
    }

    /// <summary>Shows the cards of <paramref name="tab"/> (a card a link revealed is hidden again).</summary>
    internal void SelectTab(string tab)
    {
        _session.SetupTab = tab;
        _selecting = true;
        try
        {
            if (_tabButtons.TryGetValue(tab, out var button))
            {
                button.IsChecked = true;
            }
        }
        finally
        {
            _selecting = false;
        }
        ApplyView();
    }

    /// <summary>
    /// Shows the cards of the tab in effect and of the view in effect, and the tabs that have a card in this view; a card
    /// a link revealed is hidden again.
    /// </summary>
    private void ApplyView()
    {
        var simple = _session.View == AppView.Simple;
        if (ShownByLinkNote is { Parent: Panel holder })
        {
            holder.Children.Remove(ShownByLinkNote);
        }
        ShownByLinkNote = null;
        bool InView(string section) => !(simple && HiddenInSimple.Contains(section));
        foreach (var (section, tab, card) in Cards)
        {
            card.Visibility = tab == Tab && InView(section) ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var (tab, button) in _tabButtons)
        {
            button.Visibility = Cards.Any(c => c.Tab == tab && InView(c.Section)) ? Visibility.Visible : Visibility.Collapsed;
            if (tab == Tab && button.IsChecked != true)
            {
                _selecting = true;
                button.IsChecked = true;
                _selecting = false;
            }
        }
        WizardBox.Visibility = Tab == TabAnalysis && _session.WizardReturn == "setup" ? Visibility.Visible : Visibility.Collapsed; // the way back
        IdleRow.Visibility = AtRow.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        ViewPanel.Show(_session);
    }

    private void RevealHidden(Border card)
    {
        card.Visibility = Visibility.Visible;
        if (card.Child is Panel content && ShownByLinkNote is null)
        {
            ShownByLinkNote = Spacing.Apply(new TextBlock { Text = Strings.Setup_ShownByLink, Style = (Style)FindResource("Caption") }, Spacing.Under);
            System.Windows.Automation.AutomationProperties.SetAutomationId(ShownByLinkNote, "ShownByLinkNote");
            content.Children.Insert(Math.Min(1, content.Children.Count), ShownByLinkNote); // under the card title
        }
    }

    private void ScrollToTop(FrameworkElement element) => PageScrolling.ToTop(PageScroll, element);

    /// <summary>
    /// Moving the local data restarts the program: coming from the assistant, it continues at its step after the restart
    /// (<see cref="SetupState.TakeResumeStep"/>) instead of at step 1. The settings file moves with
    /// the local data.
    /// </summary>
    internal void RememberWizardStep()
    {
        if (_session.WizardReturn != "setup")
        {
            return;
        }
        _session.Settings.WizardResumeStep = _session.WizardStep;
        try
        {
            _session.SaveSettings();
            _session.Log.Info("Setup", $"The setup assistant continues at step {_session.WizardStep + 1} after the restart");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Setup", "Step of the setup assistant not saved: " + ex.Message);
        }
    }

    /// <summary>Only the card "Ollama" (state, version, update) and the models of the expert mode: every other card may
    /// hold something typed or chosen and not applied yet.</summary>
    public void OnOllamaReady()
    {
        _loading = true;
        try
        {
            OllamaStartText.Text = OllamaText(_session.OllamaState);
            _ = ShowOllamaVersionAsync();
            ExpertPanel.Show(_session);
        }
        finally
        {
            _loading = false;
        }
    }

    public void OnShown()
    {
        _loading = true;
        try
        {
            var ctx = _session.Context;
            AnalysisPanel.Show(_session);
            ContentPanel.Show(_session);
            LanguagePanel.Show(_session);
            LimitPanel.Show(_session);
            FormatsPanel.Show(_session);
            // without an account: the reason in a box at the top, the fields stay empty (it was squeezed into "user")
            ProblemText.Text = ctx is null ? _session.Problem ?? Strings.Common_NoConfig : "";
            ProblemBox.Visibility = ctx is null ? Visibility.Visible : Visibility.Collapsed;
            ServerText.Text = ctx?.Account.Url.ToString() ?? "–";
            UserText.Text = ctx?.Account.User ?? "–";
            var folders = ctx?.Account.Folders.Select(SyncFolderRow.Of).ToList() ?? [];
            FolderList.ItemsSource = folders;
            FolderArea.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // left in the middle (sidebar), the assistant continues at its step - the button says so
            StartWizardButton.Content = _session.WizardStep > 0
                ? L10n.Format(Strings.Setup_WizardContinue, _session.WizardStep + 1, Enum.GetValues<SetupStep>().Length)
                : Strings.Setup_WizardButton;
            TokenPanel.Show(_session);

            AutostartToggle.IsEnabled = _autostart is not null;
            AutostartToggle.IsChecked = _autostart?.IsEnabled == true;
            AutostartStatus.Text = _autostart is null
                ? Strings.Setup_AutostartUnavailable
                : Strings.Setup_AutostartInfo;
            TrayToggle.IsChecked = _session.Settings.CloseToTray;
            TrayStatus.Text = TrayHint(_session.Settings.CloseToTray);
            UpdateToggle.IsChecked = _session.Settings.UpdateCheck;
            ShowUpdates();
            OllamaVersionText.Text = OllamaCardVersion.Text = "–";
            _ = ShowOllamaVersionAsync();
            ShowNewPhotos();
            BindOllamaToggle.IsChecked = _session.Settings.BindOllama;
            BindOllamaStatus.Text = BindHint(_session.Settings.BindOllama);

            ShowModels();
            ExpertPanel.Show(_session);
            OllamaHost.Text = ctx is null ? "–" : L10n.Format(Strings.Setup_ThisPcOnly, ctx.Config.Ollama.Host);
            OllamaStartText.Text = OllamaText(_session.OllamaState);

            ShowPlaces();
            AboutCard.Show(_session, _session.SponsorPage);
            ApplyView();
        }
        finally
        {
            _loading = false;
        }
    }

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _autostart is null)
        {
            return;
        }
        var want = AutostartToggle.IsChecked == true;
        try
        {
            _autostart.Set(want);
            AutostartStatus.Text = want ? Strings.Setup_AutostartOn : Strings.Setup_AutostartOff;
            _session.Log.Info("Setup", want ? "Autostart on" : "Autostart off");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            AutostartStatus.Text = Strings.Common_NotSaved;
            _session.Log.Error("Setup", "Autostart could not be saved", ex);
        }
        _loading = true;
        AutostartToggle.IsChecked = _autostart.IsEnabled; // show what is really stored
        ShowNewPhotos(); // its hint mentions the autostart
        _loading = false;
    }

    // ---- updates -------------------------------------------------------------------------------------

    private UpdateFound? Found(string product) => _session.UpdateFindings?.Found.FirstOrDefault(f => f.Product == product);

    /// <summary>The running Ollama's version as last read for this card (null: not running or not read yet).</summary>
    private Version? _ollamaVersion;

    /// <summary>
    /// The result of the last check for <paramref name="product"/>: from this session's check, otherwise as settings.json
    /// keeps it; an update installed since then counts as up to date. Null = never checked.
    /// </summary>
    internal ProductStatus? StatusOf(string product, Version? installed)
    {
        var status = _session.UpdateFindings?.StatusOf(product)
            ?? StoredUpdateStatus.Read(_session.Settings.LastUpdateStatus).FirstOrDefault(s => s.Product == product);
        return status is null ? null : status with { State = status.Now(installed) };
    }

    /// <summary>What the card says under a program's version.</summary>
    internal static string ResultText(ProductStatus status) => status.State switch
    {
        UpdateState.Newer => L10n.Format(Strings.Setup_UpdateResultNewer, status.Latest!.ToString(3)),
        UpdateState.UpToDate when status.Latest is { } l => L10n.Format(Strings.Setup_UpdateResultUpToDate, l.ToString(3)),
        UpdateState.UpToDate or UpdateState.NoRelease => Strings.Setup_UpdateResultNoRelease,
        UpdateState.Failed => Strings.Setup_UpdateResultFailed,
        _ => status.Product == Updates.OllamaProduct ? Strings.Setup_UpdateResultNotRunning : Strings.Setup_UpdateResultNotChecked,
    };

    private static void ShowResult(TextBlock text, Button whatsNew, ProductStatus? status, string name)
    {
        text.Text = status is null ? "" : ResultText(status);
        text.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        whatsNew.Visibility = status is { State: UpdateState.Newer, Latest: not null } ? Visibility.Visible : Visibility.Collapsed;
        whatsNew.Tag = status is { State: UpdateState.Newer, Latest: { } l } ? Updates.ReleasePage(status.Product, l) : null;
        AutomationProperties.SetName(whatsNew, name + ": " + Strings.Setup_WhatsNew);
    }

    /// <summary>"What's new?": the release page of the newer version in the browser.</summary>
    private void WhatsNew_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Uri page })
        {
            StatusBox.Show(UpdateBox, UpdateStatus, OpenReleasePage(page, _session.Log, "Setup") ? "" : L10n.Format(Strings.Setup_WhatsNewFailed, page.AbsoluteUri));
        }
    }

    /// <summary>Opens a release page (one of the fixed GitHub addresses of <see cref="Updates.ReleasePage"/>) in the browser.</summary>
    internal static bool OpenReleasePage(Uri page, AppLog? log, string area)
    {
        ArgumentNullException.ThrowIfNull(page);
        try
        {
            StartProcess(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            log?.Info(area, "Release page opened: " + page.AbsoluteUri);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (log is not null)
            {
                log.Warn(area, "Release page not opened: " + ex.Message); // the log only; the window shows the address
            }
            return false;
        }
    }

    /// <summary>Versions, the result of the last check per program, last check; install buttons only when there is something to install.</summary>
    private void ShowUpdates()
    {
        var last = _session.Settings.LastUpdateCheck;
        AppVersionText.Text = L10n.Format(Strings.Setup_VersionValue, AppVersion.Text);
        LastCheckText.Text = last is { } l ? Times.Shown(l) : Strings.Setup_UpdateNever; // European in every language
        ShowResult(AppResultText, AppWhatsNewButton, StatusOf(Updates.MedientaggerProduct, AppVersion.Current), Strings.App_Name);
        ShowResult(OllamaResultText, OllamaWhatsNewButton, StatusOf(Updates.OllamaProduct, _ollamaVersion), Strings.Ollama_Title);
        var ollama = Found(Updates.OllamaProduct);
        var app = Found(Updates.MedientaggerProduct);
        var missing = _session.OllamaState == OllamaStart.NotInstalled;
        OllamaInstallButton.Visibility = !_updating && (missing || ollama is not null) ? Visibility.Visible : Visibility.Collapsed;
        OllamaInstallButton.Content = missing || ollama is null ? Strings.Ollama_InstallButton : L10n.Format(Strings.Ollama_UpdateButton, ollama.Latest.Version.ToString(3));
        AppUpdateButton.Visibility = !_updating && app is not null ? Visibility.Visible : Visibility.Collapsed;
        AppUpdateButton.Content = app is null ? "" : L10n.Format(Strings.Update_Button, app.Latest.Version.ToString(3));
        UpdateNowButton.IsEnabled = !_updating;
    }

    private void UpdateToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        _session.Settings.UpdateCheck = UpdateToggle.IsChecked == true;
        try
        {
            _session.SaveSettings();
            _session.Log.Info("Setup", _session.Settings.UpdateCheck ? "Update check on (weekly)" : "Update check off");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusBox.Show(UpdateBox, UpdateStatus, Strings.Common_NotSaved);
            _session.Log.Error("Setup", "Update check setting not saved", ex);
        }
    }

    private async void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        UpdateNowButton.IsEnabled = false;
        StatusBox.Show(UpdateBox, UpdateStatus, Strings.Setup_UpdateChecking);
        try
        {
            var r = await new UpdateChecker(_session).CheckNowAsync(CancellationToken.None);
            StatusBox.Show(UpdateBox, UpdateStatus, r.Errors.Count > 0 ? Strings.Setup_UpdateFailed : r.Found.Count == 0 ? Strings.Setup_UpdateNone : "");
        }
        finally
        {
            ShowUpdates();
        }
    }

    private async void OllamaInstall_Click(object sender, RoutedEventArgs e) =>
        await InstallAsync(ct => new OllamaSetupFlow(_session).RunAsync(Window.GetWindow(this), this, ct));

    private async void AppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (Found(Updates.MedientaggerProduct) is { } app)
        {
            await InstallAsync(ct => new UpdateChecker(_session).InstallMedientaggerAsync(Window.GetWindow(this), app, this, ct));
        }
    }

    private async Task InstallAsync(Func<CancellationToken, Task<bool>> install)
    {
        if (_updating)
        {
            return;
        }
        _updating = true;
        using var cts = new CancellationTokenSource();
        _cancelUpdate = cts.Cancel;
        ShowUpdates();
        try
        {
            await install(cts.Token);
        }
        finally
        {
            _cancelUpdate = null;
            _updating = false;
            ShowUpdates();
            OllamaStartText.Text = OllamaText(_session.OllamaState);
            await ShowOllamaVersionAsync(); // an Ollama installed or updated from here
        }
    }

    /// <summary>
    /// The version of the Ollama that answers at the configured address (the installed versions on the
    /// card "Updates"); "not running" when none answers - only a running Ollama tells its version.
    /// </summary>
    internal async Task ShowOllamaVersionAsync()
    {
        var version = await _session.ReadOllamaVersion();
        _ollamaVersion = version;
        OllamaVersionText.Text = version is null
            ? Strings.Setup_OllamaVersionNone
            : L10n.Format(Strings.Setup_VersionValue, version.Build >= 0 ? version.ToString(3) : version.ToString());
        OllamaCardVersion.Text = version is null ? Strings.Setup_OllamaVersionNone : version.Build >= 0 ? version.ToString(3) : version.ToString();
        ShowUpdates(); // an Ollama updated since the last check is up to date
    }

    private void UpdateCancel_Click(object sender, RoutedEventArgs e) => _cancelUpdate?.Invoke();

    void IInstallView.Status(string text) => StatusBox.Show(UpdateBox, UpdateStatus, text);

    void IInstallView.Progress(double? value)
    {
        UpdateProgress.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateProgress.Value = value ?? 0;
    }

    void IInstallView.Cancellable(bool possible) => UpdateCancelButton.Visibility = possible ? Visibility.Visible : Visibility.Collapsed;

    private static string OllamaText(OllamaStart? state) => state switch
    {
        OllamaStart.Started => Strings.Setup_OllamaStarted,
        OllamaStart.AlreadyRunning => Strings.Setup_OllamaAlready,
        OllamaStart.NotInstalled => Strings.Setup_OllamaMissing,
        OllamaStart.Failed => Strings.Setup_OllamaFailed,
        _ => Strings.Overview_OllamaChecking,
    };

    private static string TrayHint(bool on) => on
        ? Strings.Setup_TrayOn
        : Strings.Setup_TrayOff;

    private void Tray_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var want = TrayToggle.IsChecked == true;
        _session.Settings.CloseToTray = want;
        try
        {
            _session.SaveSettings();
            TrayStatus.Text = "✓ " + TrayHint(want);
            _session.Log.Info("Setup", want ? "Close: keep running in the notification area" : "Close: exit");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TrayStatus.Text = Strings.Setup_NotSavedUntilExit;
            _session.Log.Error("Setup", "Setting \"notification area\" not saved", ex);
        }
    }

    // ---- new photos without a click -------------------------------------------------

    private static string ModeLabel(NewPhotosMode mode) => mode switch
    {
        NewPhotosMode.Time => "daily at a fixed time",
        NewPhotosMode.Manual => "only by hand",
        _ => "in the background when the PC is not in use",
    };

    /// <summary>Shows the stored choice (called with <see cref="_loading"/> set).</summary>
    private void ShowNewPhotos()
    {
        var s = _session.Settings;
        NewPhotosIdle.IsChecked = s.Mode == NewPhotosMode.Idle;
        NewPhotosTime.IsChecked = s.Mode == NewPhotosMode.Time;
        NewPhotosManual.IsChecked = s.Mode == NewPhotosMode.Manual;
        IdleMinutesBox.Text = ((int)s.IdleNeeded.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture);
        AtBox.Text = BackgroundPolicy.Clock(s.At);
        // one paragraph each (joined with a space they made one block of 249 characters); "not active yet" with the way to
        // the analysis page, where the full run starts (the tab of this page has the same name)
        var running = s.Mode == NewPhotosMode.Manual ? "" : _autostart?.IsEnabled == true ? Strings.Setup_OnlyWhileRunning : Strings.Setup_OnlyWhileRunningAutostart;
        NewPhotosHint.Inlines.Clear();
        if (!s.FullRunStarted)
        {
            var link = new Hyperlink(new Run(Strings.Overview_ToAnalysis));
            link.Click += (_, _) => _navigate("analysis#full");
            AutomationProperties.SetAutomationId(link, "NewPhotosAnalysisLink");
            NewPhotosHint.Inlines.Add(new Run(Strings.Setup_NotActiveYet + " "));
            NewPhotosHint.Inlines.Add(link);
        }
        if (running.Length > 0)
        {
            if (NewPhotosHint.Inlines.Count > 0)
            {
                NewPhotosHint.Inlines.Add(new LineBreak());
            }
            NewPhotosHint.Inlines.Add(new Run(running));
        }
        NewPhotosHintBox.Visibility = NewPhotosHint.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowNewPhotosStatus();
    }

    private void ShowNewPhotosStatus()
    {
        var b = _session.Background;
        StatusBox.Show(NewPhotosBox, NewPhotosStatus, b.LastCheck is { } at ? L10n.Format(Strings.Setup_NewPhotosStatus, at, b.LastReason.Ui) : "");
    }

    private void NewPhotos_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var mode = NewPhotosTime.IsChecked == true ? NewPhotosMode.Time : NewPhotosManual.IsChecked == true ? NewPhotosMode.Manual : NewPhotosMode.Idle;
        if (_session.Settings.Mode == mode)
        {
            return;
        }
        _session.Settings.NewPhotos = LocalSettings.Key(mode);
        SaveNewPhotos("New photos: " + ModeLabel(mode));
    }

    private void Commit_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            if (sender == IdleMinutesBox)
            {
                IdleMinutes_Commit(sender, e);
            }
            else
            {
                At_Commit(sender, e);
            }
        }
    }

    private void IdleMinutes_Commit(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var s = _session.Settings;
        if (!int.TryParse(IdleMinutesBox.Text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minutes)
            || minutes < LocalSettings.MinIdleMinutes || minutes > LocalSettings.MaxIdleMinutes)
        {
            StatusBox.Show(NewPhotosBox, NewPhotosStatus, L10n.Format(Strings.Setup_IdleInvalid, LocalSettings.MinIdleMinutes, LocalSettings.MaxIdleMinutes));
            IdleMinutesBox.Text = ((int)s.IdleNeeded.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return;
        }
        if (minutes == s.IdleMinutes)
        {
            return;
        }
        s.IdleMinutes = minutes;
        SaveNewPhotos($"New photos: after {minutes} minutes without use");
    }

    private void At_Commit(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var s = _session.Settings;
        var text = AtBox.Text.Trim();
        if (!TimeOnly.TryParseExact(text, ["H:mm", "HH:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at))
        {
            StatusBox.Show(NewPhotosBox, NewPhotosStatus, Strings.Setup_AtInvalid);
            AtBox.Text = BackgroundPolicy.Clock(s.At);
            return;
        }
        var clock = BackgroundPolicy.Clock(at);
        AtBox.Text = clock;
        if (clock == s.NewPhotosAt)
        {
            return;
        }
        s.NewPhotosAt = clock;
        SaveNewPhotos($"New photos: time {clock}");
    }

    private void SaveNewPhotos(string what)
    {
        try
        {
            _session.SaveSettings();
            _session.Log.Info("Setup", what);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusBox.Show(NewPhotosBox, NewPhotosStatus, Strings.Setup_NotSavedUntilExit);
            _session.Log.Error("Setup", "Setting \"new photos\" not saved", ex);
            return;
        }
        _loading = true;
        try
        {
            ShowNewPhotos();
        }
        finally
        {
            _loading = false;
        }
        _ = _session.Background.CheckNowAsync(); // e.g. a daily time that is now: starts right away
    }

    // ---- stop using it: all AI tags off the server -----------------------------------------------------

    /// <summary>
    /// The result of "remove all AI data" for the status of the card: what was removed in one line, then tags the user had
    /// set or deleted, files not reachable and errors - one line each - and last that the background waits for the full
    /// run. A server app without texts or descriptions holds none of ours, so nothing is said about them.
    /// </summary>
    internal static string RemovalText(RemovalSummary s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var more = (s.Texts > 0 ? ", " + L10n.Plural(s.Texts, Strings.Common_ImageTexts_One, Strings.Common_ImageTexts_Other) : "")
            + (s.Descriptions > 0 ? ", " + L10n.Plural(s.Descriptions, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other) : "");
        List<string> lines = [(s.NotAccessible > 0 || s.Errors > 0 ? "⚠ " : "✓ ") + L10n.Format(Strings.Setup_RemoveSummary,
            L10n.Plural(s.Removed, Strings.Common_AiTags_One, Strings.Common_AiTags_Other), L10n.Plural(s.Files, Strings.Common_Files_One, Strings.Common_Files_Other), more)];
        if (s.Kept > 0)
        {
            lines.Add(L10n.Format(Strings.Setup_RemoveKept, s.Kept));
        }
        if (s.NotAccessible > 0)
        {
            lines.Add(L10n.Format(Strings.Setup_RemoveNotAccessible, L10n.Plural(s.NotAccessible, Strings.Common_Files_One, Strings.Common_Files_Other)));
        }
        if (s.Errors > 0)
        {
            lines.Add(L10n.Format(Strings.Setup_RemoveErrors, s.Errors));
        }
        lines.Add(Strings.Setup_RemoveDone);
        return string.Join("\n", lines);
    }

    private async void RemoveAiTags_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            RemoveStatus("✗ " + (_session.Problem ?? Strings.Common_NoConfig));
            return;
        }
        string? token;
        try
        {
            token = _session.Vault.Load(ctx.Account.Url);
        }
        catch (CredentialException ex)
        {
            RemoveStatus(Strings.Setup_TokenUnreadable);
            _session.Log.Error("Upload", "Stored token not readable", ex);
            return;
        }
        if (token is null)
        {
            RemoveStatus(Strings.Setup_RemoveNoToken);
            return;
        }
        // no run (it would upload again meanwhile) and no upload button at the same time
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Removal)));
        if (reservation is null)
        {
            RemoveStatus(_session.Runs.Reserved is { } other ? "✗ " + L10n.Format(Strings.Common_PleaseWait, other.Ui)
                : Strings.Setup_RemoveRunGoing);
            return;
        }
        RemoveAiTagsButton.IsEnabled = false;
        try
        {
            var (tags, files, texts, descriptions) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var (t, f, x) = AiTagRemoval.Count(c);
                return (t, f, x, AiTagRemoval.CountDescriptions(c));
            });
            if (tags == 0 && texts == 0 && descriptions == 0)
            {
                RemoveStatus(Strings.Setup_RemoveNone);
                return;
            }
            var question = L10n.Format(Strings.Setup_RemoveQuestion, L10n.Plural(tags, Strings.Common_AiTags_One, Strings.Common_AiTags_Other),
                L10n.Plural(files, Strings.Common_Files_One, Strings.Common_Files_Other),
                (texts > 0 ? L10n.Format(Strings.Setup_RemoveTexts, L10n.Plural(texts, Strings.Common_ImageTexts_One, Strings.Common_ImageTexts_Other)) : "") +
                (descriptions > 0 ? L10n.Format(Strings.Setup_RemoveDescriptions, L10n.Plural(descriptions, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other)) : ""));
            if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning, Strings.Setup_RemoveQuestionTitle, question, Strings.Dialog_RemoveAiTags))
            {
                RemoveStatus(Strings.Setup_RemoveNothing);
                _session.Log.Info("Upload", "Remove all AI tags: not confirmed (user)");
                return;
            }
            // first: nothing may put them back without the user starting the full run again
            _session.Settings.FullRunStarted = false;
            try
            {
                _session.SaveSettings();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _session.Log.Warn("Upload", "Setting \"full run started\" not reset: " + ex.Message);
            }
            _session.Log.Info("Upload", $"Remove all AI tags: started ({tags} tags on {files} files, {texts} image texts, {descriptions} descriptions)");
            RemoveStatus(Strings.Setup_Removing);
            var progress = new Progress<(int Done, int Total)>(p => RemoveStatus(L10n.Format(Strings.Setup_RemovingProgress, p.Done,
                L10n.Plural(p.Total, Strings.Common_Files_One, Strings.Common_Files_Other)))); // UI thread
            var s = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = new ServerClient(ctx.Account.Url, token);
                return await new AiTagRemoval(c, client).RemoveAllAsync(DateTimeOffset.UtcNow, progress);
            });
            _session.Log.Info("Upload", $"Remove all AI tags: {s.Removed} AI tags removed from {s.Files} files; {s.Kept} kept (taken over or deleted by the user); " +
                $"{s.Texts} image texts removed{(s.TextsUnsupported ? " (server app older than 0.4.0: texts not removed)" : "")}; " +
                $"{s.Descriptions} descriptions removed{(s.DescriptionsUnsupported ? " (server app older than 0.6.0: descriptions not removed)" : "")}; " +
                $"{s.NotAccessible} files not reachable; {s.Errors} errors");
            RemoveStatus(RemovalText(s));
        }
        catch (ServerAuthException)
        {
            RemoveStatus(Strings.Setup_RemoveTokenRejected);
            _session.Log.Warn("Upload", "Remove all AI tags: token rejected (401)");
        }
        // An unexpected server answer (JSON, missing field) ends the removal with a message
        catch (Exception ex) when (ex is ServerApiException or HttpRequestException or TaskCanceledException or IOException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException
                                       or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException)
        {
            RemoveStatus(Strings.Setup_RemoveAborted);
            _session.Log.Error("Upload", "Remove all AI tags stopped", ex);
        }
        finally
        {
            RemoveAiTagsButton.IsEnabled = true;
            _loading = true;
            try
            {
                ShowNewPhotos(); // its hint depends on "started by hand"
            }
            finally
            {
                _loading = false;
            }
        }
    }

    private static string BindHint(bool on) => on
        ? Strings.Setup_BindOn
        : Strings.Setup_BindOff;

    private void BindOllama_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var want = BindOllamaToggle.IsChecked == true;
        _session.Settings.BindOllama = want;
        if (_session.Ollama is { } launcher)
        {
            launcher.Bind = want; // immediately, also for a server that is already running
        }
        try
        {
            _session.SaveSettings();
            BindOllamaStatus.Text = "✓ " + BindHint(want);
            _session.Log.Info("Setup", want ? "Ollama binding: on (ends with Media Tagger)" : "Ollama binding: off (keeps running after exit)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BindOllamaStatus.Text = Strings.Setup_NotSavedUntilExit;
            _session.Log.Error("Setup", "Setting \"Ollama binding\" not saved", ex);
        }
    }

    /// <summary>The privacy notice next to the program (PRIVACY.txt, English and German; the Setup.exe shows the same text).</summary>
    internal static string DefaultPrivacyFile => Path.Combine(AppContext.BaseDirectory, "PRIVACY.txt");

    /// <summary>Where "Open privacy notice" leads; tests point it at a missing file.</summary>
    internal string PrivacyFile { get; set; } = DefaultPrivacyFile;

    /// <summary>The privacy notice in the editor, next to the switch of the update check.</summary>
    private void Privacy_Click(object sender, RoutedEventArgs e)
    {
        if (OpenPrivacyNotice(PrivacyFile, _session.Log, "Setup") is { } failed)
        {
            StatusBox.Show(UpdateBox, UpdateStatus, failed);
        }
    }

    /// <summary>
    /// Opens the privacy notice in the editor (full path; card "Updates" and the help page). Null when it opened,
    /// otherwise the message for the window - the file is missing or the editor did not start.
    /// </summary>
    internal static string? OpenPrivacyNotice(string file, AppLog log, string area)
    {
        if (!File.Exists(file))
        {
            log.Warn(area, "Privacy notice missing: " + file);
            return Strings.Setup_PrivacyMissing;
        }
        var psi = new ProcessStartInfo(WindowsPrograms.Notepad) { UseShellExecute = false }; // full path
        psi.ArgumentList.Add(file);
        try
        {
            StartProcess(psi)?.Dispose();
            log.Info(area, "Privacy notice opened");
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn(area, "Privacy notice not opened: " + ex.Message);
            return Strings.Setup_PrivacyFailed;
        }
    }

    /// <summary>Test seam: starts a program ("open folder", "open report"); the page bench records the start instead.</summary>
    internal static Func<ProcessStartInfo, Process?> StartProcess { get; set; } = Process.Start;

    // ---- storage locations ---------------------------------------------------------------

    private void ShowPlaces()
    {
        var l = _session.Locations;
        ConfigDirText.Text = l.ConfigDir;
        DataDirText.Text = l.DataDir;
        ModelsDirText.Text = l.ModelsDir ?? L10n.Format(Strings.Setup_OllamaDefault, l.EffectiveModelsDir);
        foreach (var t in new[] { ConfigDirText, DataDirText, ModelsDirText })
        {
            t.ToolTip = t.Text;
        }
    }

    private void ShowPlacesStatus(string text, bool error = false) => StatusBox.Show(PlacesBox, PlacesStatus, (error ? "✗ " : "✓ ") + text);

    private void RemoveStatus(string text) => StatusBox.Show(RemoveBox, RemoveAiTagsStatus, text);

    private string PathOf(string tag) => tag switch
    {
        "config" => _session.Locations.ConfigDir,
        "data" => _session.Locations.DataDir,
        _ => _session.Locations.EffectiveModelsDir,
    };

    private void OpenPlace_Click(object sender, RoutedEventArgs e)
    {
        var dir = PathOf((string)((FrameworkElement)sender).Tag);
        if (!Directory.Exists(dir))
        {
            // say so instead of doing nothing at all (e.g. the models folder before the first download)
            StatusBox.Show(PlacesBox, PlacesStatus, Strings.Setup_PlaceMissing);
            return;
        }
        var psi = new ProcessStartInfo(WindowsPrograms.Explorer) { UseShellExecute = false }; // full path
        psi.ArgumentList.Add(dir);
        StartProcess(psi)?.Dispose();
    }

    private List<string> AllSyncFolders()
    {
        try
        {
            return SyncFolders.Parse(MedientaggerPaths.NextcloudCfg).SelectMany(a => a.Folders).Select(f => f.Local).ToList();
        }
        catch (Exception ex) when (ex is IOException or ConfigException or UnauthorizedAccessException)
        {
            return _session.Context?.Account.Folders.Select(f => f.Local).ToList() ?? [];
        }
    }

    private async void ChangePlace_Click(object sender, RoutedEventArgs e)
    {
        var tag = (string)((FrameworkElement)sender).Tag;
        var owner = Window.GetWindow(this);
        if (_session.RunActive)
        {
            ShowPlacesStatus(Strings.Setup_PlacesWhileRunning, error: true);
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = tag switch { "config" => Strings.Setup_PickConfig, "data" => Strings.Setup_PickData, _ => Strings.Setup_PickModels },
            InitialDirectory = Directory.Exists(PathOf(tag)) ? PathOf(tag) : null,
        };
        if (dialog.ShowDialog(owner) != true)
        {
            return;
        }
        var dir = dialog.FolderName;
        var place = tag switch { "config" => Place.Config, "data" => Place.Data, _ => Place.Models };
        if (AppLocations.Problem(dir, place, AllSyncFolders()) is { } problem)
        {
            ShowPlacesStatus(problem, error: true);
            return;
        }
        if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetFullPath(PathOf(tag)).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            ShowPlacesStatus(Strings.Setup_PlaceSame);
            return;
        }
        try
        {
            switch (place)
            {
                case Place.Config:
                    ChangeConfig(dir, owner);
                    break;
                case Place.Data:
                    ChangeData(dir, owner);
                    break;
                default:
                    await ChangeModelsAsync(dir, owner);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ConfigException)
        {
            ShowPlacesStatus(ErrorText.Reason(ex) ?? Strings.Setup_PlaceNotChanged, error: true);
            _session.Log.Warn("Locations", $"Change ({tag}) failed: {ex.Message}");
        }
        ShowPlaces();
    }

    private void ChangeConfig(string dir, Window? owner)
    {
        var useExisting = false;
        if (AppLocations.HasConfig(dir))
        {
            var answer = AppDialog.Show(owner, DialogTone.Question, Strings.Setup_UseExistingTitle, Strings.Setup_UseExistingQuestion,
                Strings.Dialog_UseExisting, Strings.Dialog_Replace, Strings.Common_Cancel, DialogChoice.Close);
            if (answer == DialogChoice.Close)
            {
                return;
            }
            useExisting = answer == DialogChoice.Primary;
        }
        _session.Locations.ChangeConfigDir(dir, useExisting, DateTimeOffset.UtcNow);
        _session.Log.Info("Locations", $"Settings + vocabulary now in {dir}{(useExisting ? " (the existing ones taken over)" : " (copied)")}");
        _session.Reload();
        ShowPlacesStatus(_session.Problem is null ? Strings.Setup_ConfigMoved : _session.Problem, _session.Problem is not null);
    }

    private void ChangeData(string dir, Window? owner)
    {
        // a folder that already holds something else: only on confirmation, default No
        if (AppLocations.IsForeignNonEmptyFolder(dir)
            && !AppDialog.Confirm(owner, DialogTone.Warning, Strings.Setup_DataForeignTitle, L10n.Format(Strings.Setup_DataForeignQuestion, dir),
                Strings.Dialog_UseFolder))
        {
            _session.Log.Info("Locations", $"{dir} not taken as the data folder: not empty and without Media Tagger data (user)");
            return;
        }
        if (!AppDialog.Confirm(owner, DialogTone.Question, Strings.Setup_DataMoveTitle, L10n.Format(Strings.Setup_DataMoveQuestion, dir),
                Strings.Dialog_MoveRestart))
        {
            return;
        }
        AppLocations.ScheduleDataMove(_session.Locations.AppDir, _session.Locations.DataDir, dir);
        RememberWizardStep(); // only once the move is planned (it may be refused): the file then moves with the data
        _session.Log.Info("Locations", $"Move of the local data to {dir} planned - restart");
        App.Restart();
    }

    private async Task ChangeModelsAsync(string dir, Window? owner)
    {
        var launcher = _session.Ollama;
        var from = _session.Locations.EffectiveModelsDir;
        var size = AppLocations.ModelsSize(from);
        var move = false;
        if (AppLocations.HasModels(dir))
        {
            AppDialog.Inform(owner, DialogTone.Info, Strings.Setup_ModelsTitle, Strings.Places_ModelsThere);
        }
        else if (size > 0)
        {
            var answer = AppDialog.Show(owner, DialogTone.Question, Strings.Setup_ModelsMoveTitle, L10n.Format(Strings.Setup_ModelsMoveQuestion, size / 1e9),
                Strings.Dialog_Move, Strings.Dialog_DontMove, Strings.Common_Cancel, DialogChoice.Close);
            if (answer == DialogChoice.Close)
            {
                return;
            }
            move = answer == DialogChoice.Primary;
        }
        // Ollama is stopped while the models move - no run may start meanwhile (also not after the question)
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Models)));
        if (reservation is null)
        {
            StatusBox.Show(PlacesBox, PlacesStatus, _session.Runs.BusyText);
            return;
        }
        var wasOurs = launcher?.StartedByUs == true;
        if (move && launcher is not null && !wasOurs && await IsOllamaAliveAsync())
        {
            throw new PlaceException(LocalText.Of(nameof(Strings.Setup_ForeignOllama)));
        }
        if (move)
        {
            launcher?.StopOwnServer();
            ShowPlacesStatus(L10n.Format(Strings.Setup_ModelsMoving, size / 1e9));
            long done = 0;
            var progress = new Progress<long>(b =>
            {
                done += b;
                StatusBox.Show(PlacesBox, PlacesStatus, L10n.Format(Strings.Setup_ModelsMovingProgress, done / 1e9, size / 1e9));
            });
            await Task.Run(() => AppLocations.MoveModels(from, dir, progress));
        }
        AppLocations.SetModelsDir(_session.Locations.AppDir, dir);
        _session.Log.Info("Locations", $"AI models now in {dir}{(move ? $" (moved from {from})" : "")}");
        _session.Reload();
        if (launcher is not null)
        {
            launcher.ModelsDir = _session.Locations.ModelsDir;
            if (wasOurs)
            {
                _session.OllamaState = await launcher.EnsureRunningAsync(OllamaLauncher.FindExecutable());
            }
        }
        ShowPlacesStatus(move ? Strings.Setup_ModelsMoved :
            wasOurs ? Strings.Setup_ModelsNextStart : Strings.Setup_ModelsWhenStarted);
    }

    private async Task<bool> IsOllamaAliveAsync()
    {
        if (_session.Context is null)
        {
            return false;
        }
        try
        {
            using var c = new OllamaClient(_session.Context.Config.Ollama.Host);
            await c.ListModelsAsync();
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

/// <summary>One sync folder of the account card: the local path, below it the server folder and its state - the texts
/// computed when the row is built (a getter would translate in a dispatcher context of the old language).</summary>
public sealed record SyncFolderRow(string Local, string Detail)
{
    public override string ToString() => $"{Local} {Detail}"; // UI Automation name

    public static SyncFolderRow Of(SyncFolder f) => new(f.Local, L10n.Format(Strings.Setup_FolderLine, f.Remote,
        f.Paused ? Strings.Setup_FolderPaused : f.VirtualFiles ? Strings.Setup_FolderVirtual : Strings.Setup_FolderActive));
}

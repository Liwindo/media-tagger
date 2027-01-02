using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Setup assistant: step by step through what a first start needs - language, Nextcloud
/// account, token, AI models and hardware, folders, sample run. Every step checks itself; "Weiter" is always possible
/// (nothing traps the user), the bar shows what is still open. Closing or finishing it marks the setup as done
/// (<see cref="LocalSettings.SetupDone"/>); it opens by itself only while the setup is incomplete
/// (<see cref="SetupState"/>) and can be started again from the setup page.
/// </summary>
public partial class WizardPage : UserControl, IPage, IInstallView
{
    private static readonly SetupStep[] Steps = Enum.GetValues<SetupStep>();
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private readonly Dictionary<SetupStep, bool> _done = [];
    private List<string> _missing = [];
    private Action? _cancelDownload; // set while a download runs (the token source itself stays local: CA1001)
    private int _shown; // the newest refresh wins (the checks are asynchronous)
    private bool _sampleDone;

    public WizardPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        TokenPanel.WithPurpose = false; // the introduction of the step says what the token is for
        LanguagePanel.TagLanguageSaved += () => _ = RefreshAsync();
        TokenPanel.TokenChanged += () => _ = RefreshAsync();
    }

    private SetupStep Current => Steps[Math.Clamp(_session.WizardStep, 0, Steps.Length - 1)];

    public void OnShown()
    {
        _session.WizardReturn = null;
        _ = RefreshAsync();
    }

    /// <summary>The step "AI" shows whether Ollama runs and has the models; the fields of the other steps keep what is
    /// typed (their panels leave a changed value alone).</summary>
    public void OnOllamaReady() => _ = RefreshAsync();

    /// <summary>The window is rebuilt: a download of this page stops (a new start of the download continues it).</summary>
    public void Detach() => _cancelDownload?.Invoke();

    private static Visibility Vis(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Sizes like Windows shows them (1 GB = 1024³ bytes).</summary>
    private static string Gb(long bytes) => L10n.Format(Strings.Common_Gb, bytes / (double)HardwareCheck.GiB);

    private static string SizeText(string model) =>
        HardwareCheck.ModelBytes(model) is { } b ? L10n.Format(Strings.Wizard_About, Gb(b)) : Strings.Wizard_SizeUnknown;

    private static string StepName(SetupStep step) => step switch
    {
        SetupStep.Language => Strings.Wizard_Step_Language,
        SetupStep.Account => Strings.Wizard_Step_Account,
        SetupStep.Token => Strings.Wizard_Step_Token,
        SetupStep.Ai => Strings.Wizard_Step_Ai,
        SetupStep.Folders => Strings.Wizard_Step_Folders,
        _ => Strings.Wizard_Step_Sample,
    };

    private static string Intro(SetupStep step) => step switch
    {
        SetupStep.Language => Strings.Wizard_Intro_Language,
        SetupStep.Account => Strings.Wizard_Intro_Account,
        SetupStep.Token => Strings.Wizard_Intro_Token,
        SetupStep.Ai => Strings.Wizard_Intro_Ai,
        SetupStep.Folders => Strings.Wizard_Intro_Folders,
        _ => Strings.Wizard_Intro_Sample,
    };

    private async Task RefreshAsync()
    {
        var gen = ++_shown;
        var step = Current;
        var index = Array.IndexOf(Steps, step);
        StepCounter.Text = L10n.Format(Strings.Wizard_StepOf, index + 1, Steps.Length);
        StepTitle.Text = StepName(step);
        StepIntro.Text = Intro(step);
        LanguagePanel.Visibility = Vis(step == SetupStep.Language);
        ViewStep.Visibility = Vis(step == SetupStep.Language);
        AccountStep.Visibility = Vis(step == SetupStep.Account);
        TokenStep.Visibility = Vis(step == SetupStep.Token);
        AiStep.Visibility = Vis(step == SetupStep.Ai);
        FoldersStep.Visibility = Vis(step == SetupStep.Folders);
        SampleStep.Visibility = Vis(step == SetupStep.Sample);
        BackButton.IsEnabled = index > 0;
        NextButton.Content = step == SetupStep.Sample ? (_sampleDone ? Strings.Wizard_ToReview : Strings.Wizard_ToSample) : Strings.Wizard_Next;

        // what is known at once
        var ctx = _session.Context;
        LanguagePanel.Show(_session);
        ViewPanel.Show(_session);
        TokenPanel.Show(_session);
        SampleLimit.Show(_session);
        _done[SetupStep.Language] = true;
        _done[SetupStep.Account] = ctx is not null;
        _done[SetupStep.Token] = TokenPanel.HasToken;
        var folders = ctx?.Config.SelectedFolders.Count ?? 0;
        _done[SetupStep.Folders] = folders > 0;
        // no account: the assistant's own text with what to do; an account with broken settings: the session's text
        StatusBox.Show(AccountBox, AccountText, ctx is null
            ? (_session.NoAccount || _session.Problem is null ? Strings.Wizard_AccountMissing : "✗ " + _session.Problem)
            : L10n.Format(Strings.Wizard_AccountFound, ctx.Account.User, ctx.Account.Url.Host,
                L10n.Plural(ctx.Account.Folders.Count, Strings.Wizard_SyncFolders_One, Strings.Wizard_SyncFolders_Other)));
        AccountFirstBox.Visibility = Vis(ctx is null);
        StatusBox.Show(FoldersBox, FoldersText, folders == 0 ? Strings.Wizard_FoldersNone
            : L10n.Plural(folders, Strings.Wizard_FoldersChosen_One, Strings.Wizard_FoldersChosen_Other));
        ShowBar(step);

        // what needs the database, Ollama or the registry
        var analysed = await Task.Run(SampleAnalysed);
        if (gen != _shown)
        {
            return;
        }
        _sampleDone = analysed > 0;
        _done[SetupStep.Sample] = _sampleDone;
        StatusBox.Show(SampleBox, SampleText, _sampleDone
            ? L10n.Format(Strings.Wizard_SampleDone, L10n.Plural(analysed, Strings.Common_Files_One, Strings.Common_Files_Other))
            : Strings.Wizard_SampleOpen);
        NextButton.Content = step == SetupStep.Sample ? (_sampleDone ? Strings.Wizard_ToReview : Strings.Wizard_ToSample) : Strings.Wizard_Next;
        ShowBar(step);
        if (step == SetupStep.Folders && folders > 0)
        {
            await CodecHint.ShowAsync(_session, all: false); // HEIC/HEVC/WebP files of the selection without the extension
        }
        await CheckAiAsync(gen, ctx);
    }

    /// <summary>Analysed files of the current sample (0 if none was drawn or the database cannot be read).</summary>
    private int SampleAnalysed()
    {
        try
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            return c.TrialFiles().Count(f => f.Status == FileStatus.Done);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            _session.Log.Warn("Setup", "Sample state not readable: " + e.Message);
            return 0;
        }
    }

    private async Task CheckAiAsync(int gen, AppContextInfo? ctx)
    {
        ModelLines.Children.Clear();
        if (ctx is null)
        {
            OllamaLine.Text = Strings.Wizard_AccountFirst;
            _done[SetupStep.Ai] = false;
            DownloadButton.Visibility = Visibility.Collapsed;
            return;
        }
        OllamaLine.Text = Strings.Wizard_Checking;
        List<string> models = [.. new[] { ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel }.Distinct(StringComparer.Ordinal)];
        IReadOnlyList<string>? installed;
        try
        {
            using var ollama = new OllamaClient(ctx.Config.Ollama.Host);
            installed = await ollama.ListModelsAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                      or KeyNotFoundException or InvalidOperationException)
        {
            installed = null; // not running / not installed
        }
        List<string> missing = installed is null ? [] : [.. models.Where(m => !installed.Contains(m))];
        var dir = _session.Locations.EffectiveModelsDir;
        var need = Situation.NeedOf(ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel);
        var hw = await Task.Run(() => CheckHardware(dir, missing, need));
        if (gen != _shown)
        {
            return;
        }
        _missing = missing;
        OllamaLine.Text = installed is not null ? Strings.Wizard_OllamaRunning
            : _session.OllamaState switch
            {
                OllamaStart.NotInstalled => Strings.Wizard_OllamaMissing,
                null => Strings.Wizard_OllamaStarting,
                _ => Strings.Wizard_OllamaNoAnswer,
            };
        ModelLines.Children.Clear();
        if (installed is not null)
        {
            for (var i = 0; i < models.Count; i++)
            {
                var m = models[i];
                var line = new TextBlock
                {
                    Text = missing.Contains(m) ? L10n.Format(Strings.Wizard_ModelMissing, m, SizeText(m)) : L10n.Format(Strings.Wizard_ModelPresent, m),
                };
                Spacing.Apply(line, Spacing.Row);
                line.SetResourceReference(StyleProperty, "Body");
                AutomationProperties.SetAutomationId(line, "Model" + (i + 1));
                ModelLines.Children.Add(line);
            }
        }
        DownloadButton.Visibility = Vis(installed is not null && missing.Count > 0 && _cancelDownload is null);
        InstallOllamaButton.Visibility = Vis(installed is null && _session.OllamaState == OllamaStart.NotInstalled && !_installing);
        var lines = HardwareLines(hw, dir);
        GpuLine.Text = lines.Gpu;
        RamLine.Text = lines.Ram;
        CommitLine.Text = lines.Commit ?? "";
        CommitLine.Visibility = Vis(lines.Commit is not null);
        SpaceLine.Text = lines.Space;
        PlaceLine.Text = lines.Place ?? "";
        PlaceLine.Visibility = Vis(lines.Place is not null);
        _done[SetupStep.Ai] = installed is not null && missing.Count == 0;
        ShowBar(Current);
    }

    /// <summary>The hardware check (tests put in their own report).</summary>
    internal Func<string, IReadOnlyList<string>, ModelNeed?, HardwareReport> CheckHardware { get; set; } = HardwareCheck.Check;

    /// <summary>
    /// The lines of the hardware check: graphics card, working memory, commit limit and place of the models (null: nothing
    /// to say), free space.
    /// </summary>
    internal static (string Gpu, string Ram, string? Commit, string Space, string? Place) HardwareLines(HardwareReport hw, string dir)
    {
        var gpu = HardwareTexts.Card(hw);
        var ram = L10n.Format(hw.LowRam ? Strings.Wizard_RamLow : Strings.Wizard_Ram, Gb(hw.RamBytes));
        var commit = hw.CommitShort ? L10n.Format(Strings.Wizard_CommitShort, Gb(hw.CommitAvailable ?? 0), Gb(hw.CommitNeeded ?? 0)) : null;
        var space = hw.FreeBytes is not { } free ? L10n.Format(Strings.Wizard_SpaceUnknown, dir)
            : hw.EnoughSpace ? L10n.Format(Strings.Wizard_Space, Gb(free), dir)
            : L10n.Format(Strings.Wizard_SpaceLow, Gb(free), Gb(hw.NeededBytes), dir);
        var place = hw.Place switch
        {
            ModelsPlace.Network => Strings.Wizard_PlaceNetwork,
            ModelsPlace.Removable => Strings.Wizard_PlaceRemovable,
            ModelsPlace.Cloud => Strings.Wizard_PlaceCloud,
            _ => null,
        };
        return (gpu, ram, commit, space, place);
    }

    /// <summary>The steps with their state: ✓ done, ○ open; the current one in bold.</summary>
    private void ShowBar(SetupStep current)
    {
        StepBar.Children.Clear();
        for (var i = 0; i < Steps.Length; i++)
        {
            var s = Steps[i];
            var done = _done.GetValueOrDefault(s);
            var item = new TextBlock
            {
                Text = L10n.Format(Strings.Wizard_StepItem, done ? "✓" : "○", i + 1, StepName(s)),
            };
            Spacing.Apply(item, Spacing.FlowItem);
            item.SetResourceReference(StyleProperty, s == current ? "BodyStrong" : "BodySecondary");
            AutomationProperties.SetAutomationId(item, "Step" + (i + 1));
            StepBar.Children.Add(item);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_session.WizardStep > 0)
        {
            _session.WizardStep--;
            _ = RefreshAsync();
        }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (Current != SetupStep.Sample)
        {
            _session.WizardStep = Array.IndexOf(Steps, Current) + 1;
            _ = RefreshAsync();
            return;
        }
        Finish("finished");
        _navigate(_sampleDone ? "review" : "analysis#trial");
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Finish($"closed at step {Array.IndexOf(Steps, Current) + 1} ({Current})");
        _navigate("overview");
    }

    /// <summary>Finished or closed: it no longer opens by itself; started again from the setup page it begins with step 1.</summary>
    private void Finish(string how)
    {
        _cancelDownload?.Invoke();
        _session.WizardStep = 0;
        _session.WizardReturn = null;
        _session.Settings.SetupDone = true;
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Setup", "Setting \"setup done\" not saved: " + ex.Message);
        }
        _session.Log.Info("Setup", "Setup assistant " + how);
    }

    private void Recheck_Click(object sender, RoutedEventArgs e)
    {
        if (Current == SetupStep.Account)
        {
            _session.Reload(); // the Nextcloud client may have been installed or signed in meanwhile
        }
        _ = RefreshAsync();
    }

    private void Folders_Click(object sender, RoutedEventArgs e)
    {
        _session.WizardReturn = "folders";
        _navigate("folders");
    }

    /// <summary>The storage locations (where the models go before they are downloaded): the setup page shows them at the
    /// top of its view with the way back (not wherever the page was last).</summary>
    private void Places_Click(object sender, RoutedEventArgs e)
    {
        _session.WizardReturn = "setup";
        _navigate("setup#places");
    }

    private void CancelDownload_Click(object sender, RoutedEventArgs e) => _cancelDownload?.Invoke();

    private bool _installing;

    /// <summary>Ollama is missing: the assistant installs it after a question (see <see cref="OllamaSetupFlow"/>).</summary>
    private async void InstallOllama_Click(object sender, RoutedEventArgs e)
    {
        if (_installing || _cancelDownload is not null)
        {
            return;
        }
        _installing = true;
        using var cts = new CancellationTokenSource();
        _cancelDownload = cts.Cancel;
        InstallOllamaButton.Visibility = Visibility.Collapsed;
        try
        {
            await new OllamaSetupFlow(_session).RunAsync(Window.GetWindow(this), this, cts.Token);
        }
        finally
        {
            _cancelDownload = null;
            _installing = false;
        }
        await RefreshAsync();
    }

    void IInstallView.Status(string text) => StatusBox.Show(DownloadBox, DownloadStatus, text);

    void IInstallView.Progress(double? value)
    {
        DownloadProgress.Visibility = Vis(value is not null);
        DownloadProgress.Value = value ?? 0;
    }

    void IInstallView.Cancellable(bool possible) => CancelDownloadButton.Visibility = Vis(possible);

    /// <summary>
    /// Missing models through the local Ollama (button after a question). Runs, uploads and the
    /// removal wait meanwhile (one reservation); the language cannot be changed (it would rebuild this page).
    /// </summary>
    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Context is not { } ctx || _missing.Count == 0 || _cancelDownload is not null)
        {
            return;
        }
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Download)));
        if (reservation is null)
        {
            StatusBox.Show(DownloadBox, DownloadStatus, _session.Runs.Reserved is { } other ? L10n.Format(Strings.Common_PleaseWait, other.Ui) : Strings.Settings_NotWhileRunning);
            return;
        }
        var models = _missing.ToList();
        var list = string.Join("\n", models.Select(m => L10n.Format(Strings.Wizard_DownloadItem, m, SizeText(m))));
        // where they go is visible before the download
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Wizard_DownloadTitle,
                L10n.Format(Strings.Wizard_DownloadQuestion, list, _session.Locations.EffectiveModelsDir), Strings.Dialog_Download))
        {
            StatusBox.Show(DownloadBox, DownloadStatus, Strings.Wizard_DownloadNothing);
            _session.Log.Info("Setup", "Model download: not confirmed (user)");
            return;
        }
        using var cts = new CancellationTokenSource();
        _cancelDownload = cts.Cancel;
        var token = cts.Token;
        DownloadButton.Visibility = Visibility.Collapsed;
        CancelDownloadButton.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        DownloadProgress.Visibility = Visibility.Visible;
        _session.Log.Info("Setup", "Model download started: " + string.Join(", ", models));
        try
        {
            using var ollama = new OllamaClient(ctx.Config.Ollama.Host);
            foreach (var model in models)
            {
                var progress = new Progress<PullProgress>(p => // created on the UI thread: reports arrive there
                {
                    var part = p.Total > 0
                        ? L10n.Format(Strings.Wizard_DownloadPercent, (double)p.Completed / p.Total, Gb(p.Total))
                        : p.Status;
                    StatusBox.Show(DownloadBox, DownloadStatus, L10n.Format(Strings.Wizard_Downloading, model, part));
                    DownloadProgress.Value = p.Total > 0 ? (double)p.Completed / p.Total : 0;
                });
                await ollama.PullAsync(model, progress, ct: token);
                _session.Log.Info("Setup", "Model downloaded: " + model);
            }
            StatusBox.Show(DownloadBox, DownloadStatus, Strings.Wizard_DownloadDone);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            StatusBox.Show(DownloadBox, DownloadStatus, Strings.Wizard_DownloadCancelled);
            _session.Log.Info("Setup", "Model download cancelled (user)");
        }
        catch (Exception ex) when (ex is ModelPullException or HttpRequestException or ConfigException or TaskCanceledException)
        {
            StatusBox.Show(DownloadBox, DownloadStatus, Strings.Wizard_DownloadFailed);
            _session.Log.Error("Setup", "Model download stopped", ex);
        }
        finally
        {
            _cancelDownload = null;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            DownloadProgress.Visibility = Visibility.Collapsed;
        }
        await RefreshAsync();
    }
}

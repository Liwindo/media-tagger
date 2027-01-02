using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// A picture card of the files analysed last: name, the tags or why the file was skipped or failed (<see cref="IsProblem"/>),
/// and the preview once decoded (kept in memory on this PC only). A class with identity: the card stays while its picture
/// arrives.
/// </summary>
public sealed class AnalysisTile(string path, string detail, bool isProblem, CatalogFile? file) : INotifyPropertyChanged
{
    private ImageBrush? _picture;

    public string Path { get; } = path;

    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    public string Detail { get; } = detail;

    public bool IsProblem { get; } = isProblem;

    internal CatalogFile? File { get; } = file;

    /// <summary>The preview; null while it loads or when the file has none.</summary>
    public ImageBrush? Picture
    {
        get => _picture;
        set
        {
            _picture = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Picture)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => $"{Name}: {Detail}"; // UI Automation name
}

/// <summary>
/// Trial run and full run. The run itself lives in <see cref="RunController"/> (shared with the background scheduler);
/// this page starts it, shows its progress - also of a run the background started - and can pause it.
/// </summary>
public partial class AnalysisPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private int _round; // latest trial round (0 = none drawn yet)
    private bool _released; // the current trial round passed the review (or the user started anyway) -> full run allowed
    private bool _assistant; // fully reviewed and above the target: the solution assistant helps
    private bool _fresh; // the sample was reviewed with other AI models - only a new sample releases these
    private int _again; // files of the sample the next trial start analyses again (other settings)
    private LocalText? _runLock; // why the full run may not start although the review passed (other models, other pipeline)
    private readonly PreviewCache _previews; // the pictures of the cards and of the file at hand
    private int _open = -1; // open files of the full run (last load; -1: unknown)
    private (int Done, int Total) _sample; // analysed files of the sample (last load)
    private string? _now; // the file at hand shown in the card "Jetzt"

    /// <summary>Edge of a card's preview: about twice the card, sharp on a high-resolution screen.</summary>
    private const int TileEdge = 400;

    public AnalysisPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        var culture = CultureInfo.CurrentUICulture;
        NowHeading.Text = Strings.Analysis_Now.ToUpper(culture);
        ShowRecentHeading(trial: false);
        _previews = new PreviewCache(session, "Analysis", capacity: Recent * 2, edge: TileEdge, quiet: true);
        var runs = session.Runs;
        runs.Started += OnRunStarted;
        runs.Status += OnRunStatus;
        runs.Progress += ShowProgress;
        runs.Finished += OnRunFinished;
        if (runs.Kind is { } going)
        {
            OnRunStarted(going); // the page is created on first visit - the background may already be running
            if (runs.WaitingStatus is { } waiting)
            {
                RunInfo.Text = waiting; // ... or a run may already wait
            }
        }
    }

    /// <summary>The window is rebuilt (language change): the run goes on, the new page shows it.</summary>
    public void Detach()
    {
        var runs = _session.Runs;
        runs.Started -= OnRunStarted;
        runs.Status -= OnRunStatus;
        runs.Progress -= ShowProgress;
        runs.Finished -= OnRunFinished;
    }

    private RunController Runs => _session.Runs;

    private void OnRunStatus(string text)
    {
        RunInfo.Text = text;
        ShowState(); // waiting, going on
    }

    private async void OnRunFinished(RunOutcome outcome)
    {
        SetRunning(false);
        ShowNow(null);
        ShowOllama(); // the run asked Ollama first and may have started it
        await LoadAsync();
        RunInfo.Text = outcome.Text; // when the background goes on stands in the hints below (LoadFullAsync)
    }

    /// <summary>The non-empty parts, one paragraph each (no paragraph over 160 characters).</summary>
    private static string Paragraphs(params string[] parts) => string.Join("\n", parts.Where(p => p.Length > 0));

    private void OnRunStarted(RunKind kind)
    {
        if (kind != RunKind.Trial)
        {
            ModeFull.IsChecked = true; // Mode_Changed does nothing while running
            // a run of the full mode passed the release check at its start; a page opened during the run loads nothing
            // from the catalog until the run ends, so it takes that from the run
            _released = true;
            RunTitle.Text = kind == RunKind.Descriptions ? Strings.Analysis_DescribeTitle : Strings.Analysis_FullTitle;
        }
        UpdateMode();
        SetRunning(true);
        RunInfo.Text = kind == RunKind.Background ? Strings.Analysis_RunningBackground : Strings.Analysis_Starting;
        ShowRunShare();
        if (Runs.Last is { } last)
        {
            ShowProgress(last); // a page built while the run goes: what it did so far
        }
        _ = ShowRecentAsync();
    }

    /// <summary>After a pause: when the background continues the full run on its own (setup → "Neue Fotos").</summary>
    private string BackgroundHint()
    {
        var s = _session.Settings;
        if (!s.FullRunStarted)
        {
            return "";
        }
        return s.Mode switch
        {
            NewPhotosMode.Idle => s.IdleNeeded.TotalMinutes == 1 ? Strings.Analysis_HintIdle_One
                : L10n.Format(Strings.Analysis_HintIdle_Other, s.IdleNeeded.TotalMinutes),
            NewPhotosMode.Time => L10n.Format(Strings.Analysis_HintTime, BackgroundPolicy.Clock(s.At)),
            _ => "",
        };
    }


    private void Assistant_Click(object sender, RoutedEventArgs e) => _navigate("review#assistant");

    // the way on from a lock only the trial run lifts (a new sample, or the sample analysed with the current settings)
    private void Trial_Click(object sender, RoutedEventArgs e) => ModeTrial.IsChecked = true;

    /// <summary>The Ollama state and what the models' digests change (the pipeline version: what is analysed again); the
    /// page has nothing to type into.</summary>
    public void OnOllamaReady() => OnShown();

    public async void OnShown()
    {
        ShowProblem();
        ShowOllama();
        if (!Runs.IsRunning)
        {
            await LoadAsync();
        }
    }

    /// <summary>What concerns Ollama and this PC for good, in every view: foreign Windows variables, card, processor, loading.</summary>
    private void ShowOllama()
    {
        StatusBox.Show(PcNoteBox, PcNote, string.Join("\n", PcNotes()));
        var variables = _session.OllamaForeignVariables;
        StatusBox.Show(OllamaVariablesBox, OllamaVariables, variables.Count == 0 ? "" : Strings.Analysis_OllamaVariables + "\n" + string.Join(", ", variables));
    }

    /// <summary>What applies to this PC for good (<see cref="HardwareTexts.PcNotes"/>), shown in every view.</summary>
    internal List<string> PcNotes()
    {
        var s = _session.Settings;
        return HardwareTexts.PcNotes(_session.CardReport(), s.OllamaOnProcessor, s.SlowLoadSecondsPerGb,
            () => _session.PlaceOf(_session.Locations.EffectiveModelsDir));
    }

    private bool Full => ModeFull.IsChecked == true;

    /// <summary>
    /// "trial" / "full": a button elsewhere leads to that run (the overview's "the full run can start", the assistant's
    /// "To the trial run") instead of the mode chosen last. While a run goes the mode follows the run
    /// (<see cref="OnRunStarted"/>).
    /// </summary>
    public void ShowSection(string section)
    {
        if (Runs.IsRunning || section is not ("trial" or "full"))
        {
            return;
        }
        (section == "full" ? ModeFull : ModeTrial).IsChecked = true; // Mode_Changed reloads the page if it changed
    }

    private async void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (FullLocked is null || Runs.IsRunning)
        {
            return;
        }
        UpdateMode();
        await LoadAsync();
    }

    /// <summary>No account or invalid settings: the reason in a message box of its own (as on the overview).</summary>
    private void ShowProblem()
    {
        var problem = _session.Context is null ? _session.Problem ?? Strings.Common_NoConfig : null;
        ProblemText.Text = problem ?? "";
        ProblemBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateMode()
    {
        FullLocked.Visibility = Full && !_released && _session.Context is not null ? Visibility.Visible : Visibility.Collapsed;
        RunHints.Visibility = Full && _session.Context is not null ? Visibility.Visible : Visibility.Collapsed;
        TagsFigure.Visibility = Full ? Visibility.Collapsed : Visibility.Visible; // the full run counts no tags
        AssistantButton.Visibility = _assistant ? Visibility.Visible : Visibility.Collapsed;
        // a lock of its own (other models, other settings) is lifted on the trial tab
        TrialButton.Visibility = Full && _runLock is not null ? Visibility.Visible : Visibility.Collapsed;
        FullLockedText.Text = _runLock is { } locked ? locked.Ui
            : L10n.Format(_assistant ? Strings.Analysis_FullLockedAssistant : Strings.Analysis_FullLocked, _session.ErrorLimit.Text());
        StartButton.IsEnabled = CanStart(Runs.IsRunning);
        StartButton.Content = Full ? Strings.Analysis_StartFull : Strings.Analysis_StartTrial;
        // the sample is analysed and waits for its review: that is the next step, the start button steps back
        var review = !Full && !Runs.IsRunning && !_fresh && !_released && !_assistant && _again == 0
                     && _sample.Total > 0 && _sample.Done == _sample.Total;
        ReviewButton.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
        if (review)
        {
            StartButton.ClearValue(StyleProperty);
        }
        else
        {
            StartButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
        }
        CancelButton.Content = Full ? Strings.Analysis_Pause : Strings.Common_Cancel;
        // a measuring tool of the developer mode - and for everybody when the AI models changed (a fresh sample)
        NewSampleButton.Visibility = !Full && _fresh ? Visibility.Visible : Visibility.Collapsed;
        GivenUpRow.Visibility = Full && _givenUp > 0 ? Visibility.Visible : Visibility.Collapsed; // tags or sentences
        RetryFailedButton.IsEnabled = !Runs.IsRunning;
        BackgroundRow.Visibility = Full && BackgroundText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // the sentences of files analysed before: a card of its own while such files wait (the full run puts them last)
        DescribeCard.Visibility = Full && _describeOnly > 0 && _session.Context is not null ? Visibility.Visible : Visibility.Collapsed;
        DescribeButton.IsEnabled = Full && CanStart(Runs.IsRunning);
        ShowState();
    }

    /// <summary>The state above the run's title: going, waiting, pausing; without a run locked, done, paused or ready.</summary>
    private void ShowState()
    {
        var state = Runs.Kind is not null
            ? Runs.IsPausing ? Strings.RunState_Pausing : Runs.Waiting is not null ? Strings.RunState_Waiting : Strings.RunState_Running
            : _session.Context is null ? ""
            : Full
                ? !_released ? Strings.RunState_Locked : _open == 0 ? Strings.RunState_Done
                  : _session.Settings.FullRunStarted ? Strings.RunState_Paused : Strings.RunState_Ready
                : _fresh ? Strings.RunState_Locked : _sample.Total > 0 && _sample.Done == _sample.Total && _again == 0 ? Strings.RunState_Done : Strings.RunState_Ready;
        RunState.Text = state.ToUpper(CultureInfo.CurrentUICulture);
        System.Windows.Automation.AutomationProperties.SetName(RunState, state);
        RunState.Visibility = state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The ring and the figure inside it: how many of how many files are analysed (<paramref name="done"/>).</summary>
    private void ShowShare(int done, int total)
    {
        var share = total == 0 ? 0 : (double)done / total;
        RunRing.Value = share;
        RingPercent.Text = total == 0 ? "–" : (Math.Floor(share * 100) / 100).ToString("P0", CultureInfo.CurrentCulture);
        StatDone.Text = total == 0 ? "–" : L10n.Format("{0:N0} / {1:N0}", done, total);
    }

    /// <summary>The share of the run going (<see cref="RunController.ShareOf"/>), as the side bar shows it.</summary>
    private void ShowRunShare()
    {
        if (Runs.Kind is { } kind)
        {
            var (done, total) = RunController.ShareOf(kind, Runs.Last, Runs.Full, Runs.OpenAtStart);
            ShowShare(done, total);
        }
    }

    private int _describeOnly; // analysed files of the selection that miss only their sentence (full run, last load)

    /// <summary>The full run once it is released; the trial run unless the sample is stale for the models.</summary>
    private bool CanStart(bool running) => !running && (Full ? _released : !_fresh);

    private int _givenUp; // files left out after Catalog.MaxAttempts failed attempts (at their tags or their sentence)

    /// <summary>"Try failed files again": every failed file gets new attempts at the next run.</summary>
    private async void RetryFailed_Click(object sender, RoutedEventArgs e) => await RetryFailedAsync();

    internal async Task RetryFailedAsync()
    {
        // Hold the run control while working - the background must not start a run in the middle
        using var reservation = Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Retry)));
        if (reservation is null)
        {
            RunInfo.Text = Runs.BusyText;
            return;
        }
        try
        {
            var n = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return c.ResetFailedAttempts();
            });
            _session.Log.Info("Analysis", $"Failed files get new attempts at the next run: {n} (user)");
            await LoadAsync();
            RunInfo.Text = Paragraphs(L10n.Format(n == 1 ? Strings.Analysis_RetryFailedDone_One : Strings.Analysis_RetryFailedDone_Other, n), RunInfo.Text);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            RunInfo.Text = Strings.Common_NotSaved;
            _session.Log.Error("Analysis", "Failed files could not be reset", ex);
        }
    }

    /// <summary>Loads of the page still running (the page bench waits for none instead of a fixed time).</summary>
    internal int Loading { get; private set; }

    private async Task LoadAsync()
    {
        Loading++;
        try
        {
            await LoadModeAsync();
        }
        finally
        {
            Loading--;
        }
    }

    private async Task LoadModeAsync()
    {
        if (Full)
        {
            await LoadFullAsync();
        }
        else
        {
            await LoadResultsAsync();
        }
        await LoadFormatsAsync();
        UpdateMode();
        await ShowRecentAsync();
    }

    /// <summary>How many RAW files a RAW review round takes (a few files: 15).</summary>
    private const int RawRoundSize = 15;

    private int _rawCandidates;

    /// <summary>
    /// Files above their size limit, RAW files next to their camera picture, and the state of RAW (waiting for
    /// its review round, round under review, failed, passed). Shown in both modes.
    /// </summary>
    private async Task LoadFormatsAsync()
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            FormatsBox.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var limit = _session.ErrorLimit;
            var (counts, raw, candidates, mainReleased) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var all = c.Files();
                var filter = FileSelection.FilterFor(c, ctx.Config);
                var sampled = c.AllTrialFiles().Select(f => f.Id).ToHashSet();
                return (FileSelection.Count(all, ctx.Config, filter), RawReleaseState.Of(c, limit),
                    FileSelection.RawCandidates(all, ctx.Config, filter).Count(f => !sampled.Contains(f.Id)),
                    // the main sample counts only as the full run sees it: passed, with the current models and settings
                    TagUploader.ReleasedForRun(c, limit, ctx.PipelineVersion));
            });
            _rawCandidates = candidates;
            var lines = new List<string>();
            if (counts.TooLarge > 0)
            {
                lines.Add(L10n.Plural(counts.TooLarge, Strings.Analysis_TooLarge_One, Strings.Analysis_TooLarge_Other));
            }
            var rawOn = ctx.Config.Files.IsOn(FormatGroup.Raw);
            var offerDraw = false;
            if (rawOn)
            {
                if (raw.Released)
                {
                    lines.Add(Strings.Analysis_RawReleased);
                }
                else if (raw.Stats is { Complete: true } s)
                {
                    lines.Add(L10n.Format(Strings.Analysis_RawRoundFailed, raw.Round, _session.Rate(s.ErrorRate ?? 0), s.Limit.Text()));
                    offerDraw = true;
                }
                else if (raw.Stats is { ToReview: 0 })
                {
                    lines.Add(L10n.Format(Strings.Analysis_RawRoundNotRun, raw.Round)); // drawn, not analysed yet
                }
                else if (raw.Stats is { } open)
                {
                    lines.Add(L10n.Format(Strings.Analysis_RawRoundOpen, raw.Round, open.Reviewed, open.ToReview));
                }
                else if (counts.RawNotReviewed > 0)
                {
                    lines.Add(L10n.Plural(counts.RawNotReviewed, Strings.Analysis_RawWaiting_One, Strings.Analysis_RawWaiting_Other));
                    offerDraw = true;
                }
                if (counts.RawTwins > 0)
                {
                    lines.Add(L10n.Plural(counts.RawTwins, Strings.Analysis_RawTwins_One, Strings.Analysis_RawTwins_Other));
                }
                // the RAW round only after the main release: the review view shows the
                // latest round, a RAW round drawn earlier hid the main sample
                if (offerDraw && candidates > 0 && !mainReleased)
                {
                    lines.Add(Strings.Analysis_RawAfterMain);
                    offerDraw = false;
                }
            }
            FormatsInfo.Text = string.Join("\n", lines);
            FormatsBox.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DrawRawButton.Visibility = offerDraw && candidates > 0 ? Visibility.Visible : Visibility.Collapsed;
            DrawRawButton.IsEnabled = !Runs.IsRunning;
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            FormatsBox.Visibility = Visibility.Collapsed;
            _session.Log.Warn("Analysis", "File formats state not readable: " + e.Message);
        }
    }

    /// <summary>A RAW review round of its own; the trial run analyses it, the review view measures it.</summary>
    private async void DrawRaw_Click(object sender, RoutedEventArgs e)
    {
        if (Runs.IsRunning || _session.Context is not { } ctx || _rawCandidates == 0)
        {
            return;
        }
        var n = Math.Min(RawRoundSize, _rawCandidates);
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Analysis_DrawRawTitle,
                L10n.Format(Strings.Analysis_DrawRawQuestion, L10n.Plural(n, Strings.Common_RawFiles_One, Strings.Common_RawFiles_Other)), Strings.Dialog_Draw))
        {
            return;
        }
        // Taken after the question - the background may have started a run while it was open
        using var reservation = Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Sample)));
        if (reservation is null)
        {
            RunInfo.Text = Runs.BusyText;
            return;
        }
        DrawRawButton.IsEnabled = false;
        var limit = _session.ErrorLimit;
        try
        {
            var (files, round, mainReleased) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                ctx.ScanSelection(c, DateTimeOffset.UtcNow);
                if (!TagUploader.ReleasedForRun(c, limit, ctx.PipelineVersion))
                {
                    return ((IReadOnlyList<CatalogFile>)[], c.TrialRound(), false); // a RAW round would hide the main sample
                }
                var drawn = c.DrawRawRound(FileSelection.RawCandidates(c.Files(), ctx.Config, FileSelection.FilterFor(c, ctx.Config)), RawRoundSize, limit, DateTimeOffset.UtcNow);
                return (drawn, c.TrialRound(), true);
            });
            if (files.Count == 0)
            {
                RunInfo.Text = mainReleased ? Strings.Analysis_RawNoneLeft : Strings.Analysis_RawAfterMain;
                return;
            }
            _session.Log.Info("Analysis", $"RAW review round {round} drawn with {files.Count} files (user)");
            ModeTrial.IsChecked = true; // the trial run analyses the new round (Mode_Changed reloads the page)
            await LoadAsync();
            RunInfo.Text = L10n.Format(Strings.Analysis_RawDrawn, round, L10n.Plural(files.Count, Strings.Common_RawFiles_One, Strings.Common_RawFiles_Other));
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException)
        {
            RunInfo.Text = ErrorText.Line(ex, Strings.Analysis_DrawFailed);
            _session.Log.Error("Analysis", "RAW sample not drawn", ex);
        }
        finally
        {
            DrawRawButton.IsEnabled = !Runs.IsRunning;
        }
    }

    /// <summary>Full run: overall progress over the selected folders (the run continues where it stopped).</summary>
    private async Task LoadFullAsync()
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            RunInfo.Text = ""; // the problem box says why
            _describeOnly = 0;
            return;
        }
        try
        {
            var pipe = ctx.CreatePipeline();
            var version = pipe.Version;
            var sentenceVersion = ctx.DescriptionVersion;
            var limit = _session.ErrorLimit;
            var (total, open, describeOnly, release, runLock, fresh, requeued, time, sentenceTime, givenUp, sentencesGivenUp, skipped) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                // a vocabulary change since the last run: queue the affected files now, so the count below is right
                VocabularyChanges.Apply(c, pipe.Vocabulary, version, DateTimeOffset.UtcNow, _session.Log);
                var files = RunController.InSelection(c, ctx.Config);
                var needing = c.NeedingAnalysis(files, version).Count;
                // analysed files that miss only the sentence (e.g. after the update that brought it): a short step each
                var sentenceOnly = RunController.DescriptionOnly(c, files, version, sentenceVersion).Count;
                return (files.Count, needing, sentenceOnly, ReleaseState.Of(c, limit), TagUploader.RunLock(c, limit, version),
                    TagUploader.NeedsFreshSample(c, version),
                    c.QueuedForReanalysis().Count(files.Select(f => f.Id).ToHashSet().Contains), c.AnalysisTime(), c.DescriptionTime(),
                    c.GivenUpCount(version), sentenceVersion is null ? 0 : c.DescriptionsGivenUp(sentenceVersion.Base),
                    files.Count(f => f.Status is FileStatus.Skipped or FileStatus.Error));
            });
            _givenUp = givenUp + sentencesGivenUp;
            _describeOnly = describeOnly;
            // the same rule as the start of the run: other models or another pipeline lock it as well
            _released = runLock is null;
            _fresh = fresh;
            _runLock = fresh || release.Released ? runLock : null; // otherwise the review is what is missing (text below)
            _assistant = SolutionAssistant.IsNeeded(release);
            _open = open;
            Runs.NoteFull(new FullRunState(total, open, runLock is null)); // the side bar shows it
            RunTitle.Text = Strings.Analysis_FullTitle;
            ShowShare(total - open, total);
            StatTags.Text = "–";
            StatSkipped.Text = skipped.ToString("N0", CultureInfo.CurrentCulture); // the files of the selection, as the overview counts them
            // remaining time from the measured times (the trial sample measures them on this PC): a new file gets its tags
            // and its sentence (counted once a sentence is measured), an analysed one only the sentence; unknown while the
            // tags of open files or the sentences of analysed ones have no measurement
            var perFile = time.AverageMs is { } tagMs ? tagMs + (sentenceVersion is null ? 0 : sentenceTime.AverageMs ?? 0) : (double?)null;
            var tagsLeft = RunEstimate.Remaining(open, perFile);
            var sentencesLeft = RunEstimate.Remaining(describeOnly, sentenceTime.AverageMs);
            var remaining = (open == 0 && describeOnly == 0) || (open > 0 && tagsLeft is null) || (describeOnly > 0 && sentencesLeft is null)
                ? null
                : (TimeSpan?)((open > 0 ? tagsLeft!.Value : TimeSpan.Zero) + (describeOnly > 0 ? sentencesLeft!.Value : TimeSpan.Zero));
            StatTime.Text = remaining is { } r ? RunEstimate.Tile(r) : "–";
            StatTimeLabel.Text = remaining is null ? Strings.Analysis_Time : Strings.Analysis_TimeLeft;
            StatTime.ToolTip = remaining is { } rest
                ? L10n.Format(Strings.Analysis_TimeLeftInfo, RunEstimate.Text(rest), (open > 0 ? perFile!.Value : sentenceTime.AverageMs!.Value) / 1000)
                : null;
            // the analysed files that get only their sentence: their card (DescribeCard) says it, with its own button
            DescribeCount.Text = L10n.Format(describeOnly == 1 ? Strings.Analysis_DescribeCount_One : Strings.Analysis_DescribeCount_Other, describeOnly,
                sentencesLeft is { } s ? $" ({RunEstimate.Text(s)})" : "");
            // the card says where the run stands; the hints below it say what was left out (with the button to try again)
            // and when the background goes on (RunHints, shown by UpdateMode)
            RunInfo.Text = requeued > 0
                ? L10n.Format(Strings.Analysis_FullInfoRequeued, total, total - open, open, requeued)
                : L10n.Format(Strings.Analysis_FullInfo, total, total - open, open);
            GivenUpText.Text = Paragraphs(
                givenUp > 0 ? L10n.Format(givenUp == 1 ? Strings.Analysis_GivenUp_One : Strings.Analysis_GivenUp_Other, givenUp, Catalog.MaxAttempts) : "",
                sentencesGivenUp > 0
                    ? L10n.Format(sentencesGivenUp == 1 ? Strings.Analysis_SentencesGivenUp_One : Strings.Analysis_SentencesGivenUp_Other, sentencesGivenUp, Catalog.MaxAttempts)
                    : "");
            BackgroundText.Text = BackgroundHint();
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException or System.Text.Json.JsonException)
        {
            RunInfo.Text = e is ConfigException or System.Text.Json.JsonException ? "✗ " + Strings.Session_ConfigInvalid : Strings.Analysis_DbUnreadable;
            _session.Log.Error("Analysis", "State of the full run not readable", e);
        }
    }


    private static string Images(int n) => L10n.Plural(n, Strings.Common_Images_One, Strings.Common_Images_Other);

    private static string Videos(int n) => L10n.Plural(n, Strings.Common_Videos_One, Strings.Common_Videos_Other);

    private static string Files(int n) => L10n.Plural(n, Strings.Common_Files_One, Strings.Common_Files_Other);

    private async Task LoadResultsAsync()
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            RunInfo.Text = ""; // the problem box says why
            return;
        }
        try
        {
            var pipe = ctx.CreatePipeline();
            var limit = _session.ErrorLimit;
            var (files, results, round, release, again, fresh) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                if (!c.HasTrial())
                {
                    return ((IReadOnlyList<CatalogFile>)[], (IReadOnlyDictionary<long, FileResult>)new Dictionary<long, FileResult>(), 0, (ReleaseState?)null, 0, false);
                }
                // blocked terms / switched-off areas: their tags go at once; other changes queue the affected files
                VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, _session.Log);
                var f = c.TrialSample(ctx.Config.Sample, FileSelection.FilterFor(c, ctx.Config).Allows, DateTimeOffset.UtcNow);
                // analysed with other settings (strictness) or queued after a vocabulary change: the next start analyses them again
                var again = c.NeedingAnalysis(f, pipe.Version).Count(x => x.Status == FileStatus.Done);
                return (f, c.Results(f.Select(x => x.Id)), c.TrialRound(), ReleaseState.Of(c, limit), again, TagUploader.NeedsFreshSample(c, pipe.Version));
            });
            ShowSample(files, results);
            _round = round;
            _released = release?.Released == true;
            _fresh = fresh;
            _again = again;
            _assistant = release is not null && SolutionAssistant.IsNeeded(release);
            RunTitle.Text = round > 1 ? L10n.Format(Strings.Analysis_TrialTitleRound, round) : Strings.Analysis_TrialTitle;
            NewSampleButton.IsEnabled = round > 0 && !Runs.IsRunning;
            var sample = ctx.Config.Sample;
            RunInfo.Text = files.Count == 0
                ? (ctx.Config.Trial.IsConfigured
                    ? Strings.Analysis_SampleConfigured
                    : L10n.Format(Strings.Analysis_SampleAuto, sample.Photos + sample.Videos, Images(sample.Photos), Videos(sample.Videos)))
                : fresh // a paragraph of its own - what to do now
                    ? Paragraphs(L10n.Format(Strings.Analysis_SampleInfo, round, Files(files.Count), Videos(files.Count(f => f.Kind == MediaKind.Video))),
                        Strings.Analysis_FreshSample)
                    : L10n.Format(Strings.Analysis_SampleInfo, round, Files(files.Count), Videos(files.Count(f => f.Kind == MediaKind.Video))) + " " +
                      (again > 0 ? L10n.Format(Strings.Analysis_SampleAgain, again) : Strings.Analysis_SampleRestart);
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException or System.Text.Json.JsonException)
        {
            RunInfo.Text = e is ConfigException or System.Text.Json.JsonException ? "✗ " + Strings.Session_ConfigInvalid : Strings.Analysis_DbUnreadable;
            _session.Log.Error("Analysis", "Results not readable", e);
        }
    }

    /// <summary>The figures of the sample: analysed (in the ring), tags, skipped and failed files, time per file.</summary>
    private void ShowSample(IReadOnlyList<CatalogFile> files, IReadOnlyDictionary<long, FileResult> results)
    {
        var done = files.Count(f => f.Status == FileStatus.Done);
        _sample = (done, files.Count);
        ShowShare(done, files.Count);
        StatTags.Text = results.Values.Sum(r => r.Tags.Count).ToString(CultureInfo.CurrentCulture);
        StatSkipped.Text = files.Count(f => f.Status is FileStatus.Skipped or FileStatus.Error).ToString("N0", CultureInfo.CurrentCulture);
        if (results.Count > 0)
        {
            StatTime.Text = L10n.Format("{0:0.0} s", results.Values.Average(r => r.DurationMs) / 1000.0);
            StatTimeLabel.Text = Strings.Analysis_PerFile;
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartAsync(Full ? RunKind.Full : RunKind.Trial);

    /// <summary>"Add only the descriptions": the sentences of the files analysed before, nothing else.</summary>
    private async void Describe_Click(object sender, RoutedEventArgs e) => await StartAsync(RunKind.Descriptions);

    /// <summary>"Analysing everything again is only worth it with names on every image type": that setting.</summary>
    private void Review_Click(object sender, RoutedEventArgs e) => _navigate("review");

    internal async Task StartAsync(RunKind kind)
    {
        if (Runs.CannotStart(kind, out var ctx, out var vocab, out var token) is { } why)
        {
            RunInfo.Text = why;
            return;
        }
        if (!ConfirmUntestedCard())
        {
            return;
        }
        if (kind is RunKind.Full or RunKind.Descriptions && !ConfirmOtherPcs())
        {
            return;
        }
        if (kind == RunKind.Full && !await ConfirmTermsBeforeFullRunAsync(ctx!))
        {
            return;
        }
        if (Runs.IsBusy)
        {
            // the background started meanwhile (a question waited for the user), or tags are being changed
            RunInfo.Text = Runs.Reserved is { } other ? L10n.Format(Strings.Common_PleaseWait, other.Ui) : RunInfo.Text;
            return;
        }
        if (kind == RunKind.Full && !_session.Settings.FullRunStarted)
        {
            // from now on the background continues the full run when the PC is not used
            _session.Settings.FullRunStarted = true;
            try
            {
                _session.SaveSettings();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _session.Log.Warn("Analysis", "Setting \"full run started\" not saved: " + ex.Message);
            }
        }
        await Runs.RunAsync(kind, ctx!, vocab!, token);
    }

    /// <summary>
    /// A graphics card below the minimum requirement: the first run by hand asks "Analyse anyway?", once per card (the
    /// answer is kept in the settings with the card's name and size). The background never asks - it starts only after a
    /// run by hand.
    /// </summary>
    internal bool ConfirmUntestedCard()
    {
        if (_session.CardReport() is not { } hw || !hw.AsksBeforeRun(_session.Settings.UntestedCardAccepted))
        {
            return true;
        }
        var card = hw.Gpu is { } g ? FormattableString.Invariant($"{g.Name} {g.DedicatedBytes / (double)HardwareCheck.GiB:0.0} GB") : "none found";
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning, Strings.Run_UntestedTitle, HardwareTexts.UntestedQuestion(hw),
                Strings.Run_UntestedAccept))
        {
            _session.Log.Info("Analysis", $"Run not started: graphics card below the minimum requirement not confirmed ({card})");
            return false;
        }
        _session.Settings.UntestedCardAccepted = HardwareCheck.CardKey(hw.Gpu);
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Analysis", "Setting \"graphics card below the minimum requirement accepted\" not saved: " + ex.Message);
        }
        _session.Log.Info("Analysis", $"Graphics card below the minimum requirement accepted for analysis ({card})");
        return true;
    }

    /// <summary>
    /// The first full run by hand: words of the user's own tags and of the sample's descriptions that are no term
    /// (<see cref="TermGaps.For"/>) - asked once whether to add them first (<see cref="TermPrompt"/>). "Open the term
    /// list" shows the suggestions there and starts nothing; "Start the run" goes on; Cancel starts nothing and asks again
    /// next time.
    /// </summary>
    internal async Task<bool> ConfirmTermsBeforeFullRunAsync(AppContextInfo ctx)
    {
        if (_session.Settings.FullRunStarted || _session.Settings.TermQuestionDone)
        {
            return true;
        }
        IReadOnlyList<TermGap> words;
        try
        {
            words = await Task.Run(() =>
            {
                var vocab = ctx.LoadVocabulary();
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return TermGaps.For(c, RunController.InSelection(c, ctx.Config), ctx.DescriptionVersion, vocab);
            });
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or ConfigException or System.Text.Json.JsonException)
        {
            _session.Log.Warn("Analysis", "Words missing from the term list not counted before the full run: " + ex.Message);
            return true; // the run itself says what is wrong with the files
        }
        if (!TermPrompt.AskBeforeFullRun(_session.Settings, words.Count))
        {
            return true;
        }
        var choice = AppDialog.Show(Window.GetWindow(this), DialogTone.Question, Strings.Run_TermsTitle,
            L10n.Format(Strings.Run_TermsQuestion, WordList(words.Select(w => w.Word).ToList(), 6)), Strings.Run_TermsToList, Strings.Run_TermsStart,
            Strings.Common_Cancel, DialogChoice.Close);
        if (choice == DialogChoice.Close)
        {
            _session.Log.Info("Analysis", $"Run not started: question on {words.Count} words missing from the term list cancelled");
            return false;
        }
        TermPrompt.Asked(_session.Settings);
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Analysis", "Setting \"term question done\" not saved: " + ex.Message);
        }
        if (choice == DialogChoice.Primary)
        {
            _session.Log.Info("Analysis", $"Run not started: {words.Count} words missing from the term list - the user opens the suggestions first");
            _navigate("approvals#gaps");
            return false;
        }
        _session.Log.Info("Analysis", $"Full run started without adding {words.Count} words missing from the term list");
        return true;
    }

    /// <summary>The first <paramref name="max"/> words, then how many more.</summary>
    internal static string WordList(IReadOnlyList<string> words, int max) =>
        string.Join(" · ", words.Take(max)) + (words.Count > max
            ? " " + L10n.Plural(words.Count - max, Strings.Terms_MoreWords_One, Strings.Terms_MoreWords_Other)
            : "");

    /// <summary>
    /// Another PC of the account uploaded AI tags: two analysing PCs remove each other's AI tags. A full run by hand asks
    /// first; "analyse anyway" accepts the other PCs for this PC (then the background runs here as well).
    /// </summary>
    internal bool ConfirmOtherPcs()
    {
        if (_session.UnacceptedOtherPcs is not { Count: > 0 } others)
        {
            return true;
        }
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Run_OtherPcQuestionTitle,
                L10n.Format(Strings.Run_OtherPcQuestion, OtherPcs.Describe(others)), Strings.Overview_OtherPcAccept))
        {
            _session.Log.Info("Analysis", $"Run not started: other PCs of this account analyse ({OtherPcs.ForLog(others)})");
            return false;
        }
        _session.AcceptOtherPcs();
        return true;
    }

    /// <summary>
    /// Draws a fresh sample (files never sampled before). After tuning on one sample its error rate is flattering; only a
    /// new sample measures honestly. The earlier rounds and the user's marks stay stored.
    /// </summary>
    private async void NewSample_Click(object sender, RoutedEventArgs e) => await NewSampleAsync();

    internal async Task NewSampleAsync()
    {
        var ctx = _session.Context;
        if (ctx is null || Runs.IsRunning || _round == 0)
        {
            return;
        }
        var t = ctx.Config.Sample;
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Analysis_NewSampleTitle,
                L10n.Format(Strings.Analysis_NewSampleDialog,
                    t.Memes > 0 ? L10n.Format(Strings.Analysis_NewSampleMemesPhotos, t.Memes, t.Photos) : Images(t.Photos), Videos(t.Videos)),
                Strings.Dialog_DrawSample))
        {
            return;
        }
        // Taken after the question - the background may have started a run while it was open
        using var reservation = Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Sample)));
        if (reservation is null)
        {
            RunInfo.Text = Runs.BusyText;
            return;
        }
        NewSampleButton.IsEnabled = false;
        try
        {
            var (files, round) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                ctx.ScanSelection(c, DateTimeOffset.UtcNow);
                var f = c.DrawNewTrial(t, FileSelection.FilterFor(c, ctx.Config).Allows, DateTimeOffset.UtcNow);
                return (f, c.TrialRound());
            });
            await LoadAsync(); // the new round: its figures and its picture cards
            if (files.Count == 0)
            {
                RunInfo.Text = Strings.Analysis_NoMoreFiles;
                _session.Log.Warn("Analysis", "New sample: no undrawn files left");
                return;
            }
            var videos = files.Count(f => f.Kind == MediaKind.Video);
            _session.Log.Info("Analysis", $"New sample {round} drawn: {files.Count} files ({videos} videos)");
            RunInfo.Text = L10n.Format(Strings.Analysis_NewSampleDone, round, Files(files.Count), Videos(videos));
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            RunInfo.Text = Strings.Analysis_DrawFailed;
            _session.Log.Error("Analysis", "New sample failed", ex);
            NewSampleButton.IsEnabled = !Runs.IsRunning;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        var trial = Runs.Kind == RunKind.Trial;
        Runs.Pause(trial ? null : BackgroundScheduler.ByHand);
        RunInfo.Text = trial ? Strings.Analysis_Cancelling : Strings.Analysis_Pausing;
    }

    private void ShowProgress(AnalysisProgress p)
    {
        ShowRunShare(); // the tile "skipped / failed" counts the files of the selection, read again after the run
        if (p.Done > 0 && p.Done < p.Total)
        {
            var remaining = TimeSpan.FromTicks(p.Elapsed.Ticks / p.Done * (p.Total - p.Done));
            StatTime.Text = RunEstimate.Tile(remaining);
            StatTimeLabel.Text = Strings.Analysis_TimeLeft;
        }
        if (!Runs.IsPausing)
        {
            RunInfo.Text = RunningText(p.Current, Runs.OneAtATime);
        }
        ShowState();
        ShowNow(p.Current);
        if (p.LastFile is { } last && (RecentList.ItemsSource is not List<AnalysisTile> shown || shown.FirstOrDefault()?.Path != last))
        {
            _ = ShowRecentAsync(); // a file is done: it leads the cards
        }
    }

    /// <summary>How many picture cards of the files analysed last the page shows.</summary>
    private const int Recent = RunController.RecentCount;

    /// <summary>
    /// The heading and link above the pictures: in the trial run the results of the sample and the way to the review,
    /// the next step there; in the full run the files analysed last and the way to all files.
    /// </summary>
    private void ShowRecentHeading(bool trial)
    {
        RecentHeading.Text = (trial ? Strings.Analysis_ResultsTrial : Strings.Analysis_ResultsFull).ToUpper(CultureInfo.CurrentUICulture);
        TextLink.Show(AllFilesLine, "", trial ? Strings.Analysis_ResultsToReview : Strings.Overview_AllFiles, trial ? "review" : "files", _navigate,
            trial ? "ResultsReviewLink" : "AllFilesLink");
    }

    /// <summary>
    /// The picture cards: the files the runs of this session finished in this mode (with why a file was skipped or failed),
    /// filled up from the catalog with the files analysed last - both of the current sample for the trial run, of the
    /// selection for the full run. Skipped and failed files have no time in the catalog: their reason shows only while
    /// they are among the session's last files.
    /// </summary>
    private async Task ShowRecentAsync()
    {
        var ctx = _session.Context;
        var trial = !Full;
        ShowRecentHeading(trial);
        var fromRuns = Runs.Recent.Where(r => r.Trial == trial).Take(Recent).ToList();
        List<AnalysisTile> tiles;
        try
        {
            tiles = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var files = c.Files().ToDictionary(f => f.RemotePath, StringComparer.Ordinal);
                HashSet<long>? allowed = ctx is null ? null
                    : trial ? c.TrialFiles().Select(f => f.Id).ToHashSet() : RunController.InSelection(c, ctx.Config).Select(f => f.Id).ToHashSet();
                var cards = fromRuns.Where(r => allowed is null || (files.GetValueOrDefault(r.Path) is { } f && allowed.Contains(f.Id)))
                    .Select(r => new AnalysisTile(r.Path, r.Status switch
                {
                    FileStatus.Skipped => L10n.Format(Strings.Analysis_Skipped, r.Detail),
                    FileStatus.Error => L10n.Format(Strings.Analysis_Error, r.Detail),
                    _ => Tags(r.Tags),
                }, r.Status != FileStatus.Done, files.GetValueOrDefault(r.Path))).ToList();
                if (cards.Count < Recent && allowed is not null)
                {
                    var shown = cards.Select(x => x.Path).ToHashSet(StringComparer.Ordinal);
                    var byId = files.Values.ToDictionary(f => f.Id);
                    var ids = c.AnalysedLast(trial ? int.MaxValue : 200).Where(allowed.Contains).Where(id => !shown.Contains(byId[id].RemotePath)).Take(Recent - cards.Count).ToList();
                    var results = c.Results(ids);
                    cards.AddRange(ids.Where(results.ContainsKey).Select(id => new AnalysisTile(byId[id].RemotePath, Tags(results[id].Tags), false, byId[id])));
                }
                return cards;
            });
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException)
        {
            _session.Log.Warn("Analysis", "Files analysed last not readable: " + e.Message);
            return;
        }
        RecentList.ItemsSource = tiles;
        NoResults.Visibility = tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tile in tiles.Where(x => x.File is not null))
        {
            var (frames, _) = await _previews.Get(tile.File!);
            if (frames is { Count: > 0 })
            {
                tile.Picture = Frozen(frames[0]);
            }
        }

        static string Tags(IReadOnlyList<string> tags) => tags.Count == 0 ? Strings.Analysis_NoSureTags : string.Join(" · ", tags);
    }

    /// <summary>The card "Jetzt" while a run goes: the file at hand (<paramref name="current"/>, its remote path), its kind
    /// and folder, its picture once decoded; null hides it.</summary>
    private async void ShowNow(string? current)
    {
        if (current is null || !Runs.IsRunning)
        {
            _now = null;
            NowCard.Visibility = Visibility.Collapsed;
            return;
        }
        if (current == _now)
        {
            return;
        }
        _now = current;
        NowCard.Visibility = Visibility.Visible;
        NowName.Text = current[(current.LastIndexOf('/') + 1)..];
        NowMeta.Text = current;
        NowPicture.Background = null;
        try
        {
            var file = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return c.Files().FirstOrDefault(f => f.RemotePath == current);
            });
            if (file is null || _now != current)
            {
                return;
            }
            NowMeta.Text = L10n.Format("{0} · {1}", file.Kind == MediaKind.Video ? Strings.Analysis_KindVideo : Strings.Analysis_KindImage, current);
            var (frames, _) = await _previews.Get(file);
            if (_now == current && frames is { Count: > 0 })
            {
                NowPicture.Background = Frozen(frames[0]);
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Warn("Analysis", "File at hand not readable: " + e.Message);
        }
    }

    private static ImageBrush Frozen(System.Windows.Media.Imaging.BitmapSource picture)
    {
        var brush = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// The status while the models work: the file at hand (<paramref name="current"/>, its remote path; null at the end)
    /// and, while they work one at a time, that they do and why.
    /// </summary>
    internal static string RunningText(string? current, LocalText? oneAtATime) =>
        Paragraphs(current is { } c ? L10n.Format(Strings.Analysis_Analysing, c[(c.LastIndexOf('/') + 1)..]) : Strings.Analysis_Finishing,
            oneAtATime?.Ui ?? "");

    private void SetRunning(bool running)
    {
        StartButton.IsEnabled = CanStart(running);
        DescribeButton.IsEnabled = Full && CanStart(running);
        CancelButton.IsEnabled = running;
        NewSampleButton.IsEnabled = !running && _round > 0;
        RetryFailedButton.IsEnabled = !running;
        ModeTrial.IsEnabled = ModeFull.IsEnabled = !running;
    }
}

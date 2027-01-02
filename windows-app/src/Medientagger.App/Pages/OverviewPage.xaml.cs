using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>What the overview offers as the next step: the way through setup, trial run, review and full run.</summary>
public enum NextStep
{
    /// <summary>No Nextcloud account or invalid settings: the setup assistant.</summary>
    Setup,

    /// <summary>No analysed file of the trial sample yet: the trial run.</summary>
    Trial,

    /// <summary>Files of the sample still to review.</summary>
    Review,

    /// <summary>Fully reviewed, error rate not below the limit: the solution assistant on the review page.</summary>
    Assistant,

    /// <summary>The sample was reviewed with other AI models: a new sample on the analysis page.</summary>
    FreshSample,

    /// <summary>The sample was analysed with other analysis settings (strictness, tag language): the full run waits for the
    /// trial run with the current ones, so the overview offers that instead of the full run.</summary>
    TrialAgain,

    /// <summary>Released, the full run never started.</summary>
    FullRun,

    /// <summary>The full run was started and files still wait.</summary>
    Continue,

    /// <summary>An analysis is running right now.</summary>
    Running,

    /// <summary>The full run was started and nothing waits any more.</summary>
    Done,

    /// <summary>Released, and sentences of the sample have no judgement yet (e.g. after the update that brought them).</summary>
    ReviewSentences,

    /// <summary>A box above asks for a decision first (terms missing from the term list, another PC analysing the account):
    /// nothing is analysed until then, so the card names that decision and has no button.</summary>
    Decide,
}

/// <summary>What the overview says about the memory of an Ollama started elsewhere.</summary>
public enum MemoryHint
{
    /// <summary>Ollama started by Media Tagger (always limited), not answering, or limited through the Windows account.</summary>
    None,

    /// <summary>An Ollama started elsewhere, and neither the Windows account nor the machine limits its prompt cache.</summary>
    Unlimited,

    /// <summary>"Limit memory" set the limit in this session, and a server from before still runs: restart it.</summary>
    Restart,
}

public partial class OverviewPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private string _nextTarget = "analysis";

    public OverviewPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        // small headings in capitals (WPF cannot space or capitalise a font by itself)
        var culture = CultureInfo.CurrentUICulture;
        NextHeading.Text = Strings.Overview_NextHeading.ToUpper(culture);
        StandHeading.Text = Strings.Overview_StandHeading.ToUpper(culture);
        RecentHeading.Text = Strings.Overview_RecentHeading.ToUpper(culture);
        TypingHint.SetFormat(SearchBox, Strings.Overview_SearchHint);
        TypingHint.SetExamples(SearchBox, SampleSearches);
        TextLink.Show(AllFilesLine, "", Strings.Overview_AllFiles, "files", navigate, "AllFilesLink");
        session.UpdatesChanged += ShowUpdates;
        session.OtherPcsChanged += ShowOtherPcs;
    }

    /// <summary>Examples for the search hint until tags of the user's own collection are uploaded.</summary>
    private static string[] SampleSearches => Strings.Overview_SearchSamples.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>How many picture cards "tagged recently" shows at most, and how many analysed files it looks through.</summary>
    private const int TileCount = 4;

    private const int TileCandidates = 64;

    /// <summary>The previews of the picture cards: small, kept in memory, without a log line for a file that has none.</summary>
    private PreviewCache? _tilePreviews;

    /// <summary>The missing terms shown in the box - exactly these are accepted or added back.</summary>
    private IReadOnlyList<string> _missing = [];
    private NextStep? _plannedStep;

    /// <summary>How many missing terms the box lists by name.</summary>
    private const int ListedTerms = 40;

    /// <summary>The window is rebuilt (language change): no updates for the old page.</summary>
    public void Detach()
    {
        _session.UpdatesChanged -= ShowUpdates;
        _session.OtherPcsChanged -= ShowOtherPcs;
    }

    /// <summary>
    /// Another PC of the Nextcloud account uploaded AI tags and the user has not accepted it for this PC: runs here wait
    /// (two analysing PCs remove each other's AI tags). The box names the PCs and offers "analyse on this PC anyway".
    /// </summary>
    internal void ShowOtherPcs()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(ShowOtherPcs);
            return;
        }
        var others = _session.UnacceptedOtherPcs;
        OtherPcBox.Visibility = others.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OtherPcText.Text = others.Count > 0 ? L10n.Format(Strings.Overview_OtherPcText, OtherPcs.Describe(others)) : "";
        ShowStep(_plannedStep);
    }

    private void OtherPcAccept_Click(object sender, RoutedEventArgs e)
    {
        _session.AcceptOtherPcs();
        OtherPcAcceptedBox.Visibility = Visibility.Visible; // the box goes; say what changed
    }

    /// <summary>A newer Medientagger or Ollama (update check): a hint with the way to the setup page.</summary>
    private void ShowUpdates()
    {
        var found = _session.UpdateFindings?.Found ?? [];
        UpdateBox.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateText.Text = L10n.Format(Strings.Overview_UpdateText, string.Join(", ",
            found.Select(f => $"{(f.Product == Updates.MedientaggerProduct ? Strings.App_Name : f.Product)} {f.Latest.Version.ToString(3)}")));
    }

    private void UpdateShow_Click(object sender, RoutedEventArgs e) => _navigate("setup#updates");

    private static string N0(int n) => n.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>How many of the user's most frequent tags the search help shows as examples.</summary>
    private const int SearchExampleCount = 8;

    /// <summary>The next step and the memory hint depend on Ollama and its models; the search field keeps its text.</summary>
    public void OnOllamaReady() => OnShown();

    public async void OnShown()
    {
        var ctx = _session.Context;
        // the same terms work in Nextcloud's own search; the link opens the user's Nextcloud (only with an account)
        var searchLine = L10n.Format(Strings.Overview_SearchLine, Strings.App_Name);
        TextLink.Show(SearchLine, searchLine, ctx is null ? null : Strings.Overview_OpenNextcloud, "nextcloud", _ => OpenNextcloud(), "OpenNextcloudButton");
        System.Windows.Automation.AutomationProperties.SetName(SearchLine, searchLine); // a text with a link has no name of its own
        ShowProblem(_session.Problem);
        ShowUpdates();
        ShowOtherPcs();
        AccountLine.Text = ctx is null ? Strings.Overview_NoAccount : L10n.Format(Strings.Overview_AccountChip, ctx.Account.User, ctx.Account.Url.Host);
        // the folder selection and its link only with an account (without one there is no selection to change)
        TextLink.Show(FolderLine, ctx is null ? ""
            : L10n.Format(Strings.Overview_FolderLine,
                L10n.Plural(ctx.Config.SelectedFolders.Count, Strings.Overview_Folders_One, Strings.Overview_Folders_Other),
                L10n.Plural(ctx.Config.ExcludedFolders.Count, Strings.Overview_Exclusions_One, Strings.Overview_Exclusions_Other)),
            ctx is null ? null : Strings.Overview_ChangeFolders, "folders", _navigate, "ChangeFoldersLink");
        if (ctx is null)
        {
            ShowStep(NextStep.Setup);
        }
        ShowMemoryHint();

        await LoadStatsAsync();
        await ShowNamesWaitingAsync();
    }

    /// <summary>View "Simple": new names waiting for a decision - the page "Approvals" is not in the navigation then.</summary>
    private async Task ShowNamesWaitingAsync()
    {
        var waiting = 0;
        if (_session.View == AppView.Simple && _session.Context is { } ctx)
        {
            try
            {
                var vocab = ctx.LoadVocabulary();
                waiting = await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    return Approvals.Pending(c, vocab).Count;
                });
            }
            catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                          or Microsoft.Data.Sqlite.SqliteException)
            {
                waiting = 0; // the page "Approvals" reports what it cannot read
            }
        }
        NamesWaitingText.Text = waiting == 0 ? "" : L10n.Plural(waiting, Strings.Overview_NamesWaiting_One, Strings.Overview_NamesWaiting_Other);
        NamesWaitingBox.Visibility = waiting == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NamesWaiting_Click(object sender, RoutedEventArgs e) => _navigate("approvals");

    private void ShowProblem(string? problem)
    {
        ProblemBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        ProblemText.Text = problem ?? "";
    }

    /// <summary>Files left out after too many failed attempts with the current pipeline (0 if the settings cannot be read).</summary>
    private static int GivenUp(Catalog catalog, AppContextInfo? ctx)
    {
        try
        {
            return ctx is null ? 0 : catalog.GivenUpCount(ctx.CreatePipeline().Version);
        }
        catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return 0; // the overview still shows its numbers; the analysis page reports a broken vocabulary
        }
    }

    /// <summary>Terms of the term list last applied that are missing from the file now (none if it cannot be read).</summary>
    private static IReadOnlyList<string> MissingTerms(Catalog catalog, AppContextInfo? ctx)
    {
        try
        {
            return ctx is null ? [] : VocabularyChanges.Missing(catalog, ctx.LoadVocabulary());
        }
        catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return []; // the analysis page reports a broken term list
        }
    }

    private void ShowMissingTerms(IReadOnlyList<string> missing)
    {
        _missing = missing;
        VocabBox.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        VocabTitle.Text = L10n.Plural(missing.Count, Strings.Overview_VocabMissing_One, Strings.Overview_VocabMissing_Other);
        VocabList.Text = Listed(missing);
        ShowStep(_plannedStep);
    }

    private static string Listed(IReadOnlyList<string> terms) =>
        string.Join(", ", terms.Take(ListedTerms)) + (terms.Count > ListedTerms ? $" … (+{N0(terms.Count - ListedTerms)})" : "");

    private async void VocabAccept_Click(object sender, RoutedEventArgs e) => await AcceptMissingAsync();

    private async void VocabRestore_Click(object sender, RoutedEventArgs e) => await RestoreMissingAsync();

    /// <summary>"Accept": after the question, the change is applied with the removal of exactly the terms shown.</summary>
    internal async Task AcceptMissingAsync()
    {
        var shown = _missing;
        if (_session.Context is not { } ctx || shown.Count == 0)
        {
            return;
        }
        if (_session.Runs.IsBusy)
        {
            ShowRefused(); // not a question that is refused afterwards
            return;
        }
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning, Strings.Overview_VocabAcceptTitle,
                L10n.Format(Strings.Overview_VocabAcceptQuestion, Listed(shown)), Strings.Overview_VocabAccept))
        {
            return;
        }
        var log = _session.Log;
        await ChangeTermListAsync(c =>
        {
            var pipe = ctx.CreatePipeline();
            var s = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log, accept: shown);
            if (s.Held)
            {
                return null; // more terms went missing meanwhile: the box shows the new list
            }
            log.Info("Overview", $"Term list: removal of {shown.Count} missing terms accepted by the user ({string.Join(", ", shown.Take(20))}" +
                                 $"{(shown.Count > 20 ? ", …" : "")})");
            return Strings.Overview_VocabAccepted;
        });
        _session.Background.CompareSoon(); // their AI tags come off the server with the next run, also in the background
    }

    /// <summary>"Add back": writes the terms shown back into the term list from the state last applied.</summary>
    internal async Task RestoreMissingAsync()
    {
        var shown = _missing;
        if (_session.Context is not { } ctx || shown.Count == 0)
        {
            return;
        }
        var log = _session.Log;
        await ChangeTermListAsync(c =>
        {
            var left = VocabularyChanges.Restore(c, ctx.VocabularyFile, shown);
            log.Info("Overview", $"Term list: {shown.Count - left.Count} missing terms added back by the user" +
                                 (left.Count > 0 ? $"; not possible: {string.Join(", ", left)}" : ""));
            return left.Count == 0 ? Strings.Overview_VocabRestored : L10n.Format(Strings.Overview_VocabNotRestored, string.Join(", ", left));
        });
    }

    /// <summary>A run is going or another action holds the run control: "pause first" or "please wait - …".</summary>
    private void ShowRefused() => StatusBox.Show(VocabResultBox, VocabResult, _session.Runs.BusyText);

    /// <summary>Runs a decision on the missing terms with the run control reserved (no run starts meanwhile), then reloads.</summary>
    private async Task ChangeTermListAsync(Func<Catalog, string?> change)
    {
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary)));
        if (reservation is null)
        {
            ShowRefused();
            return;
        }
        VocabRestoreButton.IsEnabled = VocabAcceptButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() =>
            {
                using var catalog = Catalog.Open(MedientaggerPaths.Database);
                return change(catalog);
            });
            StatusBox.Show(VocabResultBox, VocabResult, result ?? "");
            await LoadStatsAsync();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            StatusBox.Show(VocabResultBox, VocabResult, ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Error("Overview", "Decision on the missing terms not applied", ex);
        }
        finally
        {
            VocabRestoreButton.IsEnabled = VocabAcceptButton.IsEnabled = true;
        }
    }

    private async Task LoadStatsAsync()
    {
        try
        {
            var limit = _session.ErrorLimit;
            var ctx = _session.Context;
            var now = DateTimeOffset.Now;
            var termHint = ctx is not null && TermPrompt.HintPossible(_session.Settings, _session.RunActive, now); // counting the words takes a moment
            var (counts, onServer, review, fresh, trialAgain, top, givenUp, missing, pastYear, sentences, (withoutTags, termGaps), recent, termWords) = await Task.Run(() =>
            {
                using var catalog = Catalog.Open(MedientaggerPaths.Database);
                // Only what the full run takes (now or after the RAW review round) - not a format switched off,
                // a file above its limit or a RAW file next to its camera picture
                Func<CatalogFile, bool> planned = ctx is null ? _ => true : FileSelection.FilterFor(catalog, ctx.Config).IsPlanned;
                var counts = catalog.CountByStatusAndKind(planned);
                var uploaded = catalog.FilesOnServer();
                var onServer = uploaded.Count == 0 ? 0 : catalog.Files().Count(f => f.Status != FileStatus.Missing && uploaded.Contains(f.Id) && planned(f));
                var pipeline = ctx?.PipelineVersion;
                return (counts, onServer, ReleaseState.Of(catalog, limit), pipeline is not null && TagUploader.NeedsFreshSample(catalog, pipeline),
                    pipeline is not null && TagUploader.NeedsTrialRun(catalog, pipeline),
                    catalog.TopUploadedTags(SearchExampleCount), GivenUp(catalog, ctx), MissingTerms(catalog, ctx),
                    catalog.AnalysedSince(DonationAsk.YearBefore(now)), ctx is null ? null : SentenceWork.Of(catalog, ctx, limit),
                    Untagged(catalog, ctx, planned), ctx is null ? [] : RecentlyTagged(catalog, ctx, planned, uploaded),
                    termHint ? TermWords(catalog, ctx!) : []);
            });
            ShowMissingTerms(missing);
            StatOnServer.Text = N0(onServer);
            // the search hint types the user's own most frequent tags once there are some, fixed examples before; screen
            // readers get the own tags as the field's help text (the typing hint is no element of its own)
            TypingHint.SetExamples(SearchBox, top.Count == 0 ? SampleSearches : [.. top.Select(t => t.Tag)]);
            System.Windows.Automation.AutomationProperties.SetHelpText(SearchBox, top.Count == 0 ? ""
                : L10n.Format(Strings.Overview_SearchExamples, string.Join(" · ", top.Select(t => t.Tag))));
            ShowRecent(recent);
            int Sum(Func<FileStatus, MediaKind, bool> pick) => counts.Where(kv => pick(kv.Key.Status, kv.Key.Kind)).Sum(kv => kv.Value);
            var present = Sum((s, _) => s != FileStatus.Missing);
            StatTotal.Text = N0(present);
            StatTotalSub.Text =
                L10n.Plural(Sum((s, k) => s != FileStatus.Missing && k != MediaKind.Video), Strings.Overview_Images_One, Strings.Overview_Images_Other)
                + " · " + L10n.Plural(Sum((s, k) => s != FileStatus.Missing && k == MediaKind.Video), Strings.Overview_Videos_One, Strings.Overview_Videos_Other);
            var done = Sum((s, _) => s == FileStatus.Done);
            StatDone.Text = N0(done);
            ShowDoneCaption(done, withoutTags, termGaps);
            var pending = Sum((s, _) => s == FileStatus.Pending);
            StatPending.Text = N0(pending);
            var describeOnly = sentences?.DescribeOnly ?? 0;
            ShowCaption(StatPendingSub, describeOnly == 0 ? null : L10n.Format(Strings.Overview_PendingSubSentences, describeOnly,
                sentences!.DescribeOnlyTime is { } t ? $" ({RunEstimate.Text(t)})" : ""));
            ShowNamesHint(sentences);
            ShowTermsHint(termWords, now);
            StatSkipped.Text = N0(Sum((s, _) => s is FileStatus.Skipped or FileStatus.Error));
            StatSkippedSub.Text = givenUp > 0
                ? L10n.Format(Strings.Overview_SkippedSubGivenUp, givenUp, Catalog.MaxAttempts)
                : Strings.Overview_SkippedSub;
            if (ctx is not null)
            {
                // files that miss only their sentence are work of the full run too (nothing is "done" before they have it)
                var step = Next(review, pending + describeOnly, _session.Settings.FullRunStarted, _session.RunActive, fresh, trialAgain,
                    sentences?.ToJudge ?? 0);
                ShowStep(step);
                ShowThanks(step, done, pastYear, now);
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Overview", "Database not readable", e);
            StatTotal.Text = "–";
            ShowProblem(Strings.Overview_DbUnreadable);
        }
    }

    /// <summary>
    /// The analysed files without a tag (<see cref="ReviewScope.WithoutTags"/>, of what the full run takes) and whether the
    /// term list page has missing terms to show (<see cref="TermGaps"/>). Off the UI thread.
    /// </summary>
    private static (int WithoutTags, bool TermGaps) Untagged(Catalog catalog, AppContextInfo? ctx, Func<CatalogFile, bool> planned)
    {
        var files = catalog.Files().Where(f => f.Status != FileStatus.Missing && planned(f)).ToList();
        var count = ReviewScope.WithoutTags(ReviewScope.Items(catalog, files)).Count;
        if (count == 0 || ctx is not { DescriptionVersion: { } version })
        {
            return (count, false);
        }
        try
        {
            var vocab = ctx.LoadVocabulary();
            return (count, TermGaps.Find(TermGaps.Sentences(catalog, files, version, vocab), vocab).Count > 0);
        }
        catch (Exception e) when (e is ConfigException or IOException or System.Text.Json.JsonException)
        {
            return (count, false); // the term list page says what is wrong with the file
        }
    }

    /// <summary>The words missing from the term list, as its page suggests them (<see cref="TermGaps.For"/>). Off the UI thread.</summary>
    private static IReadOnlyList<string> TermWords(Catalog catalog, AppContextInfo ctx)
    {
        try
        {
            var vocab = ctx.LoadVocabulary();
            return [.. TermGaps.For(catalog, RunController.InSelection(catalog, ctx.Config), ctx.DescriptionVersion, vocab).Select(g => g.Word)];
        }
        catch (Exception e) when (e is ConfigException or IOException or System.Text.Json.JsonException)
        {
            return []; // the term list page says what is wrong with the file
        }
    }

    /// <summary>
    /// Under "Analysed": "no run yet", or how many of them have no tag, with links to go through them (the review view's
    /// option "all analysed files" exists only in the view "Alle Funktionen") and to the missing terms.
    /// </summary>
    private void ShowDoneCaption(int done, int withoutTags, bool termGaps)
    {
        if (done == 0 || withoutTags == 0)
        {
            ShowCaption(StatDoneSub, done == 0 ? Strings.Overview_NoRunYet : null);
            return;
        }
        var links = new List<(string, string, string)>();
        if (_session.View != AppView.Simple)
        {
            links.Add((Strings.Overview_ShowWithoutTags, "review#untagged", "ShowWithoutTags"));
        }
        if (termGaps)
        {
            links.Add((Strings.Overview_ShowTermGaps, "approvals#gaps", "ShowTermGaps"));
        }
        TextLink.Show(StatDoneSub, L10n.Plural(withoutTags, Strings.Overview_WithoutTags_One, Strings.Overview_WithoutTags_Other), links, _navigate);
        StatDoneSub.Visibility = Visibility.Visible;
    }

    private static void ShowCaption(TextBlock caption, string? text)
    {
        caption.Text = text ?? "";
        caption.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// The next step for a configured account: a running analysis first (but sentences of the sample to review come before
    /// it - the run writes them first, the review can go on meanwhile); before the release the trial run, its review or
    /// the solution assistant; after it the full run until nothing waits any more. After a change of the AI models the
    /// review of the sample counts for nothing: a new sample comes first (<paramref name="freshSample"/>). After a
    /// change of the strictness or tag language the trial run analyses the sample again before anything else
    /// (<paramref name="trialAgain"/>): the full run waits for it, and a review of the old tags would be lost.
    /// </summary>
    public static NextStep Next(ReleaseState release, int pending, bool fullRunStarted, bool running, bool freshSample = false, bool trialAgain = false,
        int sentencesToJudge = 0)
    {
        ArgumentNullException.ThrowIfNull(release);
        var s = release.Stats;
        return running ? (release.Released && sentencesToJudge > 0 && !freshSample && !trialAgain ? NextStep.ReviewSentences : NextStep.Running)
            : freshSample ? NextStep.FreshSample
            : trialAgain ? NextStep.TrialAgain
            : release.Released ? (sentencesToJudge > 0 ? NextStep.ReviewSentences : !fullRunStarted ? NextStep.FullRun : pending > 0 ? NextStep.Continue : NextStep.Done)
            : s.Complete ? NextStep.Assistant
            : s.ToReview > 0 ? NextStep.Review
            : NextStep.Trial;
    }

    /// <summary>
    /// Shows the step the state of the analysis calls for, unless a box above asks for a decision first (terms missing
    /// from the term list, another PC analysing the account): nothing is analysed until then, so the card names that
    /// decision. Called again when one of the boxes comes or goes; null before the first step is known.
    /// </summary>
    private void ShowStep(NextStep? planned)
    {
        _plannedStep = planned;
        if (planned is { } step)
        {
            ShowNext(VocabBox.Visibility == Visibility.Visible || OtherPcBox.Visibility == Visibility.Visible ? NextStep.Decide : step);
        }
    }

    private void ShowNext(NextStep step)
    {
        (NextTitle.Text, NextText.Text, var button) = step switch
        {
            NextStep.Decide when VocabBox.Visibility == Visibility.Visible => (Strings.Overview_NextTermsTitle, Strings.Overview_NextTermsText, (string?)null),
            NextStep.Decide => (Strings.Overview_NextOtherPcTitle, Strings.Overview_NextOtherPcText, (string?)null),
            NextStep.Setup => (Strings.Overview_NextSetupTitle, Strings.Overview_NextSetupText, Strings.Overview_ToWizard),
            NextStep.Trial => (Strings.Overview_NextTrialTitle, Strings.Overview_NextTrialText, Strings.Overview_ToAnalysis),
            NextStep.Review => (Strings.Overview_NextReviewTitle, Strings.Overview_NextReviewText, Strings.Overview_ToReview),
            NextStep.ReviewSentences => (Strings.Overview_NextSentencesTitle, Strings.Overview_NextSentencesText, Strings.Overview_ToReview),
            NextStep.Assistant => (Strings.Overview_NextAssistantTitle, Strings.Overview_NextAssistantText, Strings.Overview_ToReview),
            NextStep.FreshSample => (Strings.Overview_NextFreshTitle, Strings.Overview_NextFreshText, Strings.Overview_ToAnalysis),
            NextStep.TrialAgain => (Strings.Overview_NextTrialTitle, Strings.Overview_NextTrialAgainText, Strings.Overview_ToAnalysis),
            NextStep.FullRun => (Strings.Overview_NextFullRunTitle, Strings.Overview_NextFullRunText, Strings.Overview_ToAnalysis),
            NextStep.Continue => (Strings.Overview_NextContinueTitle, Strings.Overview_NextContinueText, Strings.Overview_ToAnalysis),
            NextStep.Running when _session.Runs.Waiting is not null => (Strings.Overview_NextWaitingTitle, Strings.Overview_NextWaitingText, Strings.Overview_ToAnalysis),
            NextStep.Running => (Strings.Overview_NextRunningTitle, Strings.Overview_NextRunningText, Strings.Overview_ToAnalysis),
            _ => (Strings.Overview_NextDoneTitle, Strings.Overview_NextDoneText, (string?)null),
        };
        _nextTarget = TargetOf(step);
        NextButton.Content = button;
        NextButton.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
        NextIcon.Data = (Geometry)FindResource(step switch
        {
            NextStep.Setup => "IconSettings",
            NextStep.Review or NextStep.Assistant or NextStep.ReviewSentences => "IconReview",
            NextStep.Done => "IconCheck",
            NextStep.Running when _session.Runs.Waiting is not null => "IconClock",
            NextStep.Decide => "IconArrowUp",
            _ => "IconPlay",
        });
        // a decision above: the colour of the box that asks for it, pointing up to it
        NextIconTile.Style = (Style)FindResource(step == NextStep.Decide ? "StepIconCaution" : "StepIcon");
        NextCard.Style = (Style)FindResource(step == NextStep.Decide ? "GlowCardCaution" : "GlowCard");
        NextSection.Visibility = Visibility.Visible;
        ShownStep = step;
    }

    /// <summary>
    /// The request for support at this step of the overview (inviting, never pushy, <see cref="DonationAsk"/>): the thanks
    /// in the moment of success - when everything is analysed after the full run -, later at most once a year, never
    /// during a run, only while there is a donation page.
    /// </summary>
    internal static DonationRequest RequestFor(NextStep step, LocalSettings settings, Uri? donationPage, DateTimeOffset now, int analysedPastYear) =>
        DonationAsk.Due(settings, donationPage, step == NextStep.Done, step == NextStep.Running, now, analysedPastYear);

    /// <summary>The request shown now (None while the box is hidden).</summary>
    private DonationRequest _request;

    private void ShowThanks(NextStep step, int analysed, int analysedPastYear, DateTimeOffset now)
    {
        if (DonationAsk.StartYear(_session.Settings, now))
        {
            SaveDonationSettings("Donation thanks of an earlier version: the year starts now");
        }
        _request = RequestFor(step, _session.Settings, _session.SponsorPage, now, analysedPastYear);
        if (_request == DonationRequest.Thanks)
        {
            ThanksTitle.Text = Strings.Overview_ThanksTitle;
            ThanksText.Text = L10n.Plural(analysed, Strings.Overview_ThanksText_One, Strings.Overview_ThanksText_Other);
        }
        else if (_request == DonationRequest.Yearly)
        {
            ThanksTitle.Text = Strings.Overview_YearTitle;
            ThanksText.Text = L10n.Plural(analysedPastYear, Strings.Overview_YearText_One, Strings.Overview_YearText_Other);
        }
        ThanksBox.Visibility = _request == DonationRequest.None ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ThanksDonate_Click(object sender, RoutedEventArgs e)
    {
        if (_session.SponsorPage is not { } page)
        {
            return; // the box is hidden then
        }
        if (AboutCard.OpenDonationPage(page, _session.Log, "Overview"))
        {
            EndRequest(forGood: false, "used");
        }
        else
        {
            // the browser did not open: the address stays to be opened by hand, the request comes again until it works
            ThanksFailed.Text = AboutCard.FailedText(page);
            ThanksFailed.Visibility = Visibility.Visible;
        }
    }

    private void ThanksLater_Click(object sender, RoutedEventArgs e) => EndRequest(forGood: false, "later");

    private void ThanksNever_Click(object sender, RoutedEventArgs e) => EndRequest(forGood: true, "turned off");

    /// <summary>Any button ends the request: until the next year, or for good.</summary>
    private void EndRequest(bool forGood, string how)
    {
        ThanksBox.Visibility = Visibility.Collapsed;
        var what = _request == DonationRequest.Yearly ? "Yearly donation request" : "Donation thanks";
        _request = DonationRequest.None;
        DonationAsk.End(_session.Settings, DateTimeOffset.Now, forGood);
        SaveDonationSettings($"{what} {how}");
    }

    private void SaveDonationSettings(string what)
    {
        try
        {
            _session.SaveSettings();
            _session.Log.Info("Overview", what);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Error("Overview", what + " - setting not saved", ex);
        }
    }

    /// <summary>The next step shown now (null until the page knows it).</summary>
    internal NextStep? ShownStep { get; private set; }

    private void Next_Click(object sender, RoutedEventArgs e) => _navigate(_nextTarget);

    /// <summary>
    /// The setting "names on every image type" is off (after the update to it, existing settings keep it off): what
    /// switching it on would analyse again and about how long, until the user switches it on or closes the hint for good.
    /// </summary>
    private void ShowNamesHint(SentenceWork? work)
    {
        var show = work is { NamesAgain: > 0 } && _session.Context is { Config.Analysis.NamesOnAllTypes: false } && !_session.Settings.NamesHintDone;
        NamesHintBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            NamesHintText.Text = L10n.Format(work!.NamesAgain == 1 ? Strings.Overview_NamesHintText_One : Strings.Overview_NamesHintText_Other, work.NamesAgain,
                work.NamesAgainTime is { } t ? $" ({RunEstimate.Text(t)})" : "");
        }
    }

    private void NamesHintShow_Click(object sender, RoutedEventArgs e) => _navigate("setup#analysis");

    /// <summary>The words of the hint on the term list shown now (empty while it is hidden).</summary>
    private IReadOnlyList<string> _termWords = [];

    /// <summary>
    /// Words missing from the term list (<see cref="TermPrompt.HintDue"/>): three of them as examples and the way to the
    /// suggestions; any button ends the hint.
    /// </summary>
    private void ShowTermsHint(IReadOnlyList<string> words, DateTimeOffset now)
    {
        var show = TermPrompt.HintDue(_session.Settings, words, _session.RunActive, now);
        _termWords = show ? words : [];
        TermsHintBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            TermsHintText.Text = L10n.Format(Strings.Overview_TermsHintText, string.Join(", ", words.Take(TermPrompt.HintExamples)));
        }
    }

    private void TermsHintShow_Click(object sender, RoutedEventArgs e)
    {
        EndTermsHint(forGood: false, "opened");
        _navigate("approvals#gaps");
    }

    private void TermsHintLater_Click(object sender, RoutedEventArgs e) => EndTermsHint(forGood: false, "later");

    private void TermsHintOff_Click(object sender, RoutedEventArgs e) => EndTermsHint(forGood: true, "turned off");

    private void EndTermsHint(bool forGood, string how)
    {
        TermPrompt.EndHint(_session.Settings, _termWords, DateTimeOffset.Now, forGood);
        TermsHintBox.Visibility = Visibility.Collapsed;
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Overview", "Hint on words for the term list: not saved as ended: " + ex.Message);
        }
        _session.Log.Info("Overview", $"Hint on {_termWords.Count} words for the term list {how}");
        _termWords = [];
    }

    private void NamesHintDone_Click(object sender, RoutedEventArgs e)
    {
        _session.Settings.NamesHintDone = true;
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Overview", "Hint on names on every image type: not saved as closed: " + ex.Message);
        }
        _session.Log.Info("Overview", "Hint on names on every image type closed for good (user)");
        NamesHintBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>Where the next-step button leads - to the place that step means: "the full run can start" to the analysis
    /// page in its full mode, "the solution assistant" to the review page with the assistant open.</summary>
    public static string TargetOf(NextStep step) => step switch
    {
        NextStep.Setup => "wizard",
        NextStep.Trial or NextStep.FreshSample or NextStep.TrialAgain => "analysis#trial",
        NextStep.Review or NextStep.ReviewSentences => "review",
        NextStep.Assistant => "review#assistant",
        NextStep.FullRun or NextStep.Continue => "analysis#full",
        NextStep.Running => "analysis", // the page follows the run that goes
        _ => "",
    };

    /// <summary>Opens the user's own Nextcloud in the browser (the https address from the Nextcloud client, nothing else).</summary>
    private void OpenNextcloud()
    {
        if (_session.Context?.Account.Url is { Scheme: "https" } url)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            _session.Log.Info("Overview", "Nextcloud opened in the browser");
        }
    }

    /// <summary>Enter in the search: the page "Dateien" with these words (the same search: name, folder, tag, description).</summary>
    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = Search();
        }
    }

    /// <summary>"Search" beside the field: like Enter; with an empty field the line below says what to type.</summary>
    private void Search_Click(object sender, RoutedEventArgs e)
    {
        if (!Search())
        {
            SearchBox.Focus();
        }
    }

    /// <summary>Opens the page "Dateien" with the words of the field; false when it holds none.</summary>
    internal bool Search()
    {
        if (SearchBox.Text.Trim() is not { Length: > 0 } words)
        {
            return false;
        }
        _navigate(FilesPage.SearchTarget(words));
        return true;
    }

    /// <summary>
    /// The files analysed last that keep a tag (none marked wrong), of what the full run takes, newest first, at most
    /// <see cref="TileCount"/>; each with whether its tags are in Nextcloud. Off the UI thread.
    /// </summary>
    private static List<RecentTile> RecentlyTagged(Catalog catalog, AppContextInfo ctx, Func<CatalogFile, bool> planned, IReadOnlySet<long> uploaded)
    {
        var ids = catalog.AnalysedLast(TileCandidates);
        if (ids.Count == 0)
        {
            return [];
        }
        var wanted = ids.ToHashSet();
        var files = FileSelection.InFolders(catalog.Files().Where(f => wanted.Contains(f.Id)), ctx.Config).Where(planned).ToDictionary(f => f.Id);
        var results = catalog.Results(ids);
        var wrong = catalog.WrongTags(ids);
        var tiles = new List<RecentTile>();
        foreach (var id in ids)
        {
            if (!files.TryGetValue(id, out var file) || results.GetValueOrDefault(id) is not { } result)
            {
                continue;
            }
            var tags = result.Tags.Where(t => wrong.GetValueOrDefault(id)?.Contains(t) != true).ToList();
            if (tags.Count == 0)
            {
                continue;
            }
            tiles.Add(new RecentTile(file, Path.GetFileName(file.RemotePath), string.Join(" · ", tags),
                uploaded.Contains(id) ? Strings.Overview_TileInNextcloud : Strings.Overview_TileNotUploaded));
            if (tiles.Count == TileCount)
            {
                break;
            }
        }
        return tiles;
    }

    /// <summary>The picture cards: the section only when there is a tagged file; previews follow as they are decoded.</summary>
    private async void ShowRecent(List<RecentTile> tiles)
    {
        RecentTiles.ItemsSource = tiles;
        RecentSection.Visibility = tiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _tilePreviews ??= new PreviewCache(_session, "Overview", capacity: TileCount * 2, edge: TileEdge, quiet: true);
        foreach (var tile in tiles)
        {
            var (frames, _) = await _tilePreviews.Get(tile.File);
            if (frames is { Count: > 0 })
            {
                var picture = new ImageBrush(frames[0]) { Stretch = Stretch.UniformToFill };
                picture.Freeze();
                tile.Picture = picture;
            }
        }
    }

    /// <summary>Edge of a card's preview: about twice the card, sharp on a high-resolution screen.</summary>
    private const int TileEdge = 400;

    /// <summary>
    /// <see cref="OllamaMemory"/>: an Ollama that runs outside Media Tagger without the limit gets
    /// a hint with a button; after the button the overview says how to restart Ollama, as long as a server from before the
    /// button still runs. An Ollama started by Media Tagger always has the limit (<see cref="OllamaLauncher"/>); without an
    /// answering Ollama there is nothing to say. The account and the processes are only read when they matter.
    /// </summary>
    internal static MemoryHint MemoryHintFor(OllamaStart? state, bool startedByUs, DateTime? setAt, Func<bool> accountLimits,
        Func<IReadOnlyList<DateTime>> serverStarts) =>
        state != OllamaStart.AlreadyRunning || startedByUs ? MemoryHint.None
        : setAt is { } at ? (serverStarts().Any(s => s < at) ? MemoryHint.Restart : MemoryHint.None)
        : accountLimits() ? MemoryHint.None
        : MemoryHint.Unlimited;

    /// <summary>The memory hint the page shows (for tests).</summary>
    internal MemoryHint ShownMemoryHint { get; private set; }

    internal void ShowMemoryHint()
    {
        var s = _session;
        var hint = MemoryHintFor(s.OllamaState, s.Ollama?.StartedByUs == true, s.OllamaMemorySetAt, s.OllamaMemoryLimited, s.OllamaServerStarts);
        ShownMemoryHint = hint;
        MemoryBox.Visibility = hint == MemoryHint.Unlimited ? Visibility.Visible : Visibility.Collapsed;
        MemoryResultBox.Visibility = hint == MemoryHint.Restart ? Visibility.Visible : Visibility.Collapsed;
        MemoryResult.Text = Strings.Overview_MemorySet;
        MemoryRestart.Visibility = Visibility.Visible;
        if (hint == MemoryHint.Unlimited && !s.OllamaMemoryHintLogged)
        {
            s.OllamaMemoryHintLogged = true;
            s.Log.Warn("Ollama", "Runs outside Media Tagger without a prompt cache limit (LLAMA_ARG_CACHE_RAM not set for the Windows account) - the overview offers to set it");
        }
    }

    private async void MemoryLimit_Click(object sender, RoutedEventArgs e) => await LimitOllamaMemoryAsync();

    /// <summary>"Limit memory": after the question, sets LLAMA_ARG_CACHE_RAM=0 for the Windows account and says how to restart Ollama.</summary>
    internal async Task LimitOllamaMemoryAsync()
    {
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Overview_MemoryQuestionTitle, Strings.Overview_MemoryQuestion,
                Strings.Overview_MemoryLimit))
        {
            return;
        }
        var set = _session.SetOllamaMemoryLimit;
        try
        {
            await Task.Run(set); // Windows tells every open window about the change, which can take a moment
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            _session.Log.Error("Overview", "LLAMA_ARG_CACHE_RAM could not be set for the Windows account", ex);
            MemoryResult.Text = Strings.Common_NotSaved;
            MemoryRestart.Visibility = Visibility.Collapsed;
            MemoryResultBox.Visibility = Visibility.Visible;
            return;
        }
        _session.OllamaMemorySetAt = DateTime.Now;
        _session.Log.Info("Ollama", "LLAMA_ARG_CACHE_RAM=0 set for the Windows account by the user - takes effect when Ollama restarts");
        ShowMemoryHint();
    }
}

/// <summary>
/// A picture card of "tagged recently": file name, tags, whether they are in Nextcloud, and the preview once decoded
/// (kept in memory on this PC only). A class with identity: the card stays the same object while its picture arrives.
/// </summary>
internal sealed class RecentTile(CatalogFile file, string name, string tags, string badge) : System.ComponentModel.INotifyPropertyChanged
{
    private ImageBrush? _picture;

    public CatalogFile File { get; } = file;

    public string Name { get; } = name;

    public string Tags { get; } = tags;

    public string Badge { get; } = badge;

    /// <summary>The preview; null while it loads or when the file has none.</summary>
    public ImageBrush? Picture
    {
        get => _picture;
        set
        {
            _picture = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Picture)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Name for screen readers.</summary>
    public override string ToString() => $"{Name}, {Tags}, {Badge}";
}
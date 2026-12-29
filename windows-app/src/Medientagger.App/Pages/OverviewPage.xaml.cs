using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

public sealed record ConnectionRow(string Label, string Detail, Geometry Icon, Brush Brush)
{
    public override string ToString() => $"{Label}: {Detail}"; // UI Automation name (the icon repeats the state)
}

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
    private (DateTime At, string Detail, bool Ok)? _serverCheck;
    private string _nextTarget = "analysis";

    public OverviewPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        // texts with the chosen error limit are set in code, not by x:Static
        RateTarget.Text = L10n.Format(Strings.Review_RateTarget, session.ErrorLimit.Text());
        AccuracyText.Text = Strings.Overview_GateLocked;
        session.UpdatesChanged += ShowUpdates;
        session.OtherPcsChanged += ShowOtherPcs;
    }


    /// <summary>The missing terms shown in the box - exactly these are accepted or added back.</summary>
    private IReadOnlyList<string> _missing = [];

    /// <summary>How many missing terms the box lists by name.</summary>
    private const int ListedTerms = 40;

    /// <summary>Set by <see cref="Detach"/>: checks still waiting end without a log line.</summary>
    private bool _detached;

    /// <summary>Cancels the Ollama checks still waiting (the token sources stay local: CA1001).</summary>
    private Action? _cancelChecks;

    /// <summary>The window is rebuilt (language change): no updates for the old page, its pending checks end.</summary>
    public void Detach()
    {
        _session.UpdatesChanged -= ShowUpdates;
        _session.OtherPcsChanged -= ShowOtherPcs;
        _detached = true;
        _cancelChecks?.Invoke();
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

    public async void OnShown()
    {
        var ctx = _session.Context;
        SearchText.Text = L10n.Format(Strings.Overview_SearchText, Strings.App_Name);
        OpenNextcloudButton.IsEnabled = ctx is not null;
        ShowProblem(_session.Problem);
        ShowUpdates();
        ShowOtherPcs();
        LocalPath.Text = MedientaggerPaths.LocalHome;
        AccountLine.Text = ctx is null ? Strings.Overview_NoAccount
            : L10n.Format(Strings.Overview_AccountLine, ctx.Account.User, ctx.Account.Url.Host,
                L10n.Plural(ctx.Config.SelectedFolders.Count, Strings.Overview_Folders_One, Strings.Overview_Folders_Other),
                L10n.Plural(ctx.Config.ExcludedFolders.Count, Strings.Overview_Exclusions_One, Strings.Overview_Exclusions_Other));
        if (ctx is null)
        {
            ShowNext(NextStep.Setup);
        }
        ShowTechnique();

        await LoadStatsAsync();
        await ShowNamesWaitingAsync();
        await LoadConnectionsAsync();
    }

    /// <summary>A connection shows an error (no token, server, Ollama, models) - as last checked.</summary>
    private bool _connectionFailed;

    /// <summary>
    /// The cards "Connections" and "Local on this PC": the view "Simple" shows the connections only while one fails
    /// (something to act on), the local data not at all.
    /// </summary>
    private void ShowTechnique()
    {
        var simple = _session.View == AppView.Simple;
        ConnectionsCard.Visibility = !simple || _connectionFailed ? Visibility.Visible : Visibility.Collapsed;
        LocalCard.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        TechRow.Visibility = ConnectionsCard.Visibility == Visibility.Visible || LocalCard.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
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
            var (counts, onServer, review, fresh, trialAgain, top, givenUp, missing, pastYear, sentences, judged, (withoutTags, termGaps)) = await Task.Run(() =>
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
                    ctx is null ? null : DescriptionReviewStats.Of(catalog, limit, ctx.DescriptionVersion), Untagged(catalog, ctx, planned));
            });
            ShowMissingTerms(missing);
            ShowAccuracy(review);
            ShowSentences(judged);
            StatOnServer.Text = N0(onServer);
            SearchExamples.Text = top.Count == 0 ? Strings.Overview_SearchNoTags
                : L10n.Format(Strings.Overview_SearchExamples, string.Join(" · ", top.Select(t => t.Tag)));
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
            StatSkipped.Text = N0(Sum((s, _) => s is FileStatus.Skipped or FileStatus.Error));
            StatSkippedSub.Text = givenUp > 0
                ? L10n.Format(Strings.Overview_SkippedSubGivenUp, givenUp, Catalog.MaxAttempts)
                : Strings.Overview_SkippedSub;
            if (ctx is not null)
            {
                // files that miss only their sentence are work of the full run too (nothing is "done" before they have it)
                var step = Next(review, pending + describeOnly, _session.Settings.FullRunStarted, _session.RunActive, fresh, trialAgain,
                    sentences?.ToJudge ?? 0);
                ShowNext(step);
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
            links.Add((Strings.Overview_ShowTermGaps, "terms#gaps", "ShowTermGaps"));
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

    private void ShowNext(NextStep step)
    {
        (NextTitle.Text, NextText.Text, var button) = step switch
        {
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
            _ => "IconPlay",
        });
        NextCard.Visibility = Visibility.Visible;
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
    private void OpenNextcloud_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Context?.Account.Url is { Scheme: "https" } url)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            _session.Log.Info("Overview", "Nextcloud opened in the browser");
        }
    }

    /// <summary>The sample with the figures of the review page and a short state; what to do about it says the next step.</summary>
    private void ShowAccuracy(ReleaseState release)
    {
        var s = release.Stats;
        var limit = s.Limit.Text();
        RateTarget.Text = L10n.Format(Strings.Review_RateTarget, limit);
        var any = s.ToReview > 0;
        SampleReviewed.Text = any ? $"{s.Reviewed} / {s.ToReview}" : "–";
        SampleWrong.Text = any ? $"{s.Wrong} / {s.Tags}" : "–";
        AccuracyValue.Text = s.ErrorRate is { } rate ? _session.Rate(rate) : "–"; // never rounded across the chosen limit
        var passed = release.Released;
        AccuracyGate.Style = (Style)FindResource(passed ? "SuccessBox" : s.Complete ? "CautionBox" : "InfoBox");
        AccuracyIcon.Data = (Geometry)FindResource(passed ? "IconCheck" : s.Complete ? "IconWarning" : "IconLock");
        AccuracyIcon.Stroke = (Brush)FindResource(passed ? "SystemFillColorSuccessBrush" : s.Complete ? "SystemFillColorCautionBrush" : "AccentTextFillColorPrimaryBrush");
        AccuracyText.Text = s.Passed ? L10n.Format(Strings.Overview_GatePassed, limit)
            : release.OverrideValid ? L10n.Format(Strings.Overview_GateOverride, limit)
            : s.Complete ? L10n.Format(Strings.Overview_GateComplete, limit)
            : !any ? Strings.Overview_GateLocked
            : L10n.Plural(s.ToReview - s.Reviewed, Strings.Overview_GateRemaining_One, Strings.Overview_GateRemaining_Other);
    }

    /// <summary>
    /// The descriptions' own error rate under the tags' (they are released apart from them): what is still to review,
    /// passed or not - hidden while the sample has no sentence.
    /// </summary>
    private void ShowSentences(DescriptionReviewStats? d)
    {
        SentenceBox.Visibility = d is { ToReview: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (d is not { ToReview: > 0 })
        {
            return;
        }
        var limit = d.Limit.Text();
        SentenceText.Text = !d.Complete
            ? L10n.Plural(d.ToReview - d.Reviewed, Strings.Overview_SentencesOpen_One, Strings.Overview_SentencesOpen_Other)
            : L10n.Format(d.Passed ? Strings.Overview_SentencesPassed : Strings.Overview_SentencesFailed, d.Wrong, d.ToReview, _session.Rate(d.ErrorRate ?? 0), limit);
        SentenceBox.Style = (Style)FindResource(d.Passed ? "SuccessBox" : d.Complete ? "CautionBox" : "InfoBox");
        SentenceIcon.Data = (Geometry)FindResource(d.Passed ? "IconCheck" : d.Complete ? "IconWarning" : "IconLock");
        SentenceIcon.Stroke = (Brush)FindResource(d.Passed ? "SystemFillColorSuccessBrush" : d.Complete ? "SystemFillColorCautionBrush" : "AccentTextFillColorPrimaryBrush");
    }

    private async Task LoadConnectionsAsync()
    {
        var ok = (Brush)FindResource("SystemFillColorSuccessBrush");
        var warn = (Brush)FindResource("SystemFillColorCautionBrush");
        var bad = (Brush)FindResource("SystemFillColorCriticalBrush");
        var check = (Geometry)FindResource("IconCheck");
        var cross = (Geometry)FindResource("IconCross");
        var info = (Geometry)FindResource("IconInfo");
        var ctx = _session.Context;
        var rows = new List<ConnectionRow>();

        if (ctx is null)
        {
            rows.Add(new("Nextcloud", Strings.Overview_NoConfig, cross, bad));
        }
        else
        {
            string? token = null;
            try
            {
                token = _session.Vault.Load(ctx.Account.Url);
            }
            catch (CredentialException e)
            {
                _session.Log.Error("Overview", "Stored token not readable", e); // shown as "no token" below
            }
            if (token is null)
            {
                rows.Add(new(Strings.Overview_Server, Strings.Overview_NoToken, cross, bad));
            }
            else
            {
                if (_serverCheck is not { } c || DateTime.UtcNow - c.At > TimeSpan.FromMinutes(5))
                {
                    try
                    {
                        using var client = new ServerClient(ctx.Account.Url, token);
                        var me = await client.WhoAmIAsync();
                        _serverCheck = (DateTime.UtcNow, L10n.Format(Strings.Overview_ServerApp, me.AppVersion), true);
                        await _session.NoteDevicesAsync(client, me);
                        if (me.ReportsLanguage)
                        {
                            _session.NoteAccountLanguage(me.Language); // may rebuild the window in the account's language
                        }
                    }
                    catch (Exception e) when (e is ServerApiException or HttpRequestException or TaskCanceledException)
                    {
                        if (_detached)
                        {
                            return;
                        }
                        _session.Log.Warn("Overview", $"Nextcloud server not reachable: {e.Message}");
                        _serverCheck = (DateTime.UtcNow, Strings.Overview_Unreachable, false);
                    }
                }
                rows.Add(new(Strings.Overview_Server, _serverCheck.Value.Detail, _serverCheck.Value.Ok ? check : cross, _serverCheck.Value.Ok ? ok : bad));
            }
        }

        var state = _session.OllamaState;
        ShowMemoryHint();
        var ollamaDetail = state switch
        {
            OllamaStart.AlreadyRunning => Strings.Overview_OllamaRunning,
            OllamaStart.Started => Strings.Overview_OllamaStarted,
            OllamaStart.NotInstalled => Strings.Overview_OllamaNotInstalled,
            OllamaStart.Failed => Strings.Overview_OllamaFailed,
            _ => Strings.Overview_OllamaChecking,
        };
        var ollamaOk = state is OllamaStart.AlreadyRunning or OllamaStart.Started;
        if (ollamaOk && ctx is not null)
        {
            using var cts = new CancellationTokenSource();
            _cancelChecks += cts.Cancel;
            try
            {
                using var ollama = new OllamaClient(ctx.Config.Ollama.Host);
                var models = await ollama.ListModelsAsync(cts.Token);
                var needed = new[] { ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel };
                var missing = needed.Where(m => !models.Contains(m)).ToList();
                ollamaDetail = missing.Count == 0 ? L10n.Format(Strings.Overview_ModelsPresent, ollamaDetail)
                    : L10n.Format(Strings.Overview_ModelsMissing, ollamaDetail, string.Join(", ", missing));
                ollamaOk = missing.Count == 0;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                if (_detached)
                {
                    return;
                }
                _session.Log.Warn("Overview", $"Ollama does not answer: {e.Message}");
                ollamaDetail = L10n.Format(Strings.Overview_NoAnswer, ollamaDetail);
                ollamaOk = false;
            }
            finally
            {
                _cancelChecks -= cts.Cancel;
            }
        }
        rows.Add(new(Strings.Overview_Ollama, ollamaDetail, ollamaOk ? check : state is null ? info : cross, ollamaOk ? ok : state is null ? warn : bad));
        Connections.ItemsSource = rows;
        _connectionFailed = rows.Any(r => ReferenceEquals(r.Brush, bad));
        ShowTechnique();
    }

    private void Folders_Click(object sender, RoutedEventArgs e) => _navigate("folders");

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

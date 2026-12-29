using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>One file in the review list (mutable: marks change while the user works).</summary>
public sealed class ReviewRow(CatalogFile file, FileResult result, IEnumerable<string> wrong, IEnumerable<string> missing, bool reviewed) : INotifyPropertyChanged
{
    public CatalogFile File { get; } = file;

    public FileResult Result { get; } = result;

    public HashSet<string> Wrong { get; } = new(wrong, StringComparer.Ordinal);

    public List<string> Missing { get; } = [.. missing];

    public bool Reviewed { get; set; } = reviewed;

    /// <summary>The file's current sentence (null: none to judge - not made yet, an own video, another round).</summary>
    public string? Sentence { get; init; }

    /// <summary>The user judged <see cref="Sentence"/> (marked it or went on with "Geprüft, weiter").</summary>
    public bool SentenceJudged { get; set; }

    /// <summary>The user marked <see cref="Sentence"/> as wrong.</summary>
    public bool SentenceWrong { get; set; }

    /// <summary>The user's own sentence (option "all analysed files"; null: none) - shown instead of <see cref="Sentence"/>.</summary>
    public string? OwnSentence { get; set; }

    /// <summary><see cref="OwnSentence"/> is not in Nextcloud yet.</summary>
    public bool OwnWaiting { get; set; }

    /// <summary>A row of the option "all analysed files": "reviewed" means checked, and a sentence is no review of the sample -
    /// one left as it is keeps no file open.</summary>
    public bool CheckOnly { get; init; }

    /// <summary>Something of the file is still to look at: its tags, or a sentence that came later (after the update that brought it).</summary>
    public bool Open => !Reviewed || (!CheckOnly && Sentence is not null && !SentenceJudged);

    public string Name => File.RemotePath[(File.RemotePath.LastIndexOf('/') + 1)..];

    public string Path => File.RemotePath;

    public string Mark => Open ? "•" : "✓";

    public Brush MarkBrush => (Brush)Application.Current.FindResource(Open ? "TextFillColorSecondaryBrush" : "SystemFillColorSuccessBrush");

    public string WrongText => string.Join(" · ", new[]
    {
        Result.Tags.Count == 0 ? Strings.Review_RowNoTags : null,
        Result.Tags.Count(Wrong.Contains) is var n and > 0 ? L10n.Format(Strings.Review_RowWrong, n) : null,
        Missing.Count > 0 ? L10n.Format(Strings.Review_RowMissing, Missing.Count) : null,
        SentenceWrong ? Strings.Review_RowSentenceWrong : null,
    }.OfType<string>());

    /// <summary>Tags seen at the last review (empty if never reviewed): unseen ones are marked "neu".</summary>
    public IReadOnlySet<string> Seen { get; init; } = new HashSet<string>();

    /// <summary>Kept by the recorded release although new tags came since the user's look (<see cref="ReviewItem.Held"/>); ends with a look.</summary>
    public bool Held { get; init; }

    /// <summary>Tags of the AI the user deleted in Nextcloud (option "all analysed files").</summary>
    public IReadOnlySet<string> Gone { get; init; } = new HashSet<string>();

    /// <summary>Proposals the checks rejected (option "all analysed files"; the source of the suggestions).</summary>
    public IReadOnlyList<Candidate> Rejected { get; init; } = [];

    public ReviewItem ToItem() => new(File, Result, Wrong, Reviewed)
    {
        Missing = Missing.ToHashSet(StringComparer.Ordinal), Seen = Seen, Held = Held && !Reviewed, Gone = Gone,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Changed()
    {
        foreach (var p in new[] { nameof(Mark), nameof(MarkBrush), nameof(WrongText) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        }
    }

    public override string ToString() => $"{Mark} {Name} {WrongText}".TrimEnd(); // UI Automation name
}

/// <summary>A choice of a filter of the option "all analysed files": null value = everything; <paramref name="WithoutTags"/>:
/// the files without a tag (<see cref="ReviewScope.WithoutTags"/>). The label is built with the list (texts of bindings
/// are never translated in a getter).</summary>
public sealed record ReviewFilterChoice(string? Value, string Label, bool WithoutTags = false)
{
    public override string ToString() => Label; // UI Automation name (screen readers, tests\ui\review_view.ps1)
}

/// <summary>
/// The user looks at each analysed trial file (the frames the models saw, shown only in this window) and clicks the
/// wrong tags; "Geprüft, weiter" counts the file. Result: the measured error rate that gates the upload. Images are
/// decoded locally and never leave the PC. As an option (never the default) the page goes through
/// every analysed file of the folder selection, filtered by folder, term and free words (<see cref="ReviewScope"/>): marks
/// of tags and sentence and added tags as in the sample, "Geprüft, weiter" only checks the file (no review of the sample,
/// no error rate, no sentence judged right) and the automatic sync takes tags and sentences marked wrong off Nextcloud
/// (<see cref="ManualTagSync"/>).
/// </summary>
public partial class ReviewPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly PreviewCache _previews;
    private List<ReviewRow> _rows = [];
    private IReadOnlyList<string> _terms = [];
    private Vocabulary? _vocab;
    private GateOverride? _override; // "Trotzdem starten" of the current round
    private bool _rawRound; // the shown round is a RAW review round
    private DescriptionReviewStats? _sentences; // the sentences of the sample: their own error rate and release (null: none)
    private bool _loading;

    /// <summary>
    /// Option "all analysed files" instead of the sample - never the default: every new page shows
    /// the sample. "Geprüft, weiter" there checks the file (<see cref="Catalog.MarkChecked"/>, no review of the sample).
    /// </summary>
    private bool _all;
    private List<ReviewRow> _allRows = []; // every analysed file of the selection; _rows holds those the filters let through
    private Dictionary<long, string> _allSentences = []; // the current sentence of each of them (the search looks into it)
    private readonly System.Windows.Threading.DispatcherTimer _searchDelay; // the search waits for a pause in typing
    private IReadOnlySet<long> _measured = new HashSet<long>(); // files of the measured sample (option: their marks change the error rate)
    private bool _fillingFilters;
    private bool _assistantWasOpen; // the sample's assistant comes back as it was
    private readonly bool _ready;

    /// <summary>The page is loading (the page bench waits for the end instead of a fixed time).</summary>
    internal bool IsLoading => _loading;

    private bool _completeLogged;

    /// <summary>
    /// The page's catalog writes (marks, missing tags, "reviewed") in the order they were asked for: each
    /// used its own task and connection before, and two quick switches of a chip while the catalog was busy finished in
    /// any order - the database could say "right" while the chip showed "wrong" (the tag went up, the measured error rate
    /// came out too low). Uploading waits for the queue. UI thread only.
    /// </summary>
    private Task _writes = Task.CompletedTask;

    /// <summary>Writes asked for and not done yet (the page bench waits for none instead of a fixed time).</summary>
    internal int WritesPending { get; private set; }

    /// <summary>Queues a write behind the earlier ones and returns when it is done (its own errors included).</summary>
    private Task InOrder(Func<Task> write)
    {
        WritesPending++;
        var next = After(_writes, write);
        _writes = next;
        return next;

        async Task After(Task before, Func<Task> write)
        {
            try
            {
                await Task.WhenAny(before); // never throws: an earlier write reports its own failure
                await write();
            }
            finally
            {
                WritesPending--; // UI thread: the awaits above come back to it
            }
        }
    }

    private readonly Action<string>? _navigate;

    /// <param name="navigate">Opens another page (links of the solution assistant); null: the links are left out.</param>
    public ReviewPage(AppSession session, Action<string>? navigate = null)
    {
        _session = session;
        _navigate = navigate;
        _previews = new PreviewCache(session, "Review");
        InitializeComponent();
        SentenceHost.WrongChanged += SentenceWrongAsync;
        SentenceHost.Saving += SaveOwnSentenceAsync;
        SentenceHost.UsingModel += UseModelSentenceAsync;
        // texts with the chosen error limit are set in code, not by x:Static
        EmptyText.Text = L10n.Format(Strings.Review_EmptyText, session.ErrorLimit.Text());
        RateTarget.Text = L10n.Format(Strings.Review_RateTarget, session.ErrorLimit.Text());
        // the file list as wide as the user left it
        if (session.Settings.ReviewListWidth is { } width && width >= ListColumn.MinWidth)
        {
            ListColumn.Width = new GridLength(width);
        }
        // the file view keeps its MinWidth by itself: the splitter stops there, and in a narrower window the grid shrinks
        // the list (ReviewListWidthTests; a clamp of our own is not needed)
        AllNote.Text = Strings.Review_AllNote;
        TextLink.Show(Step1Undo, Strings.Review_Step1Undo, Strings.Common_ToApprovals, "approvals", _navigate, "Step1UndoLink");
        _searchDelay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            if (_all && !_loading)
            {
                ShowAllRows(Current?.File.Id);
            }
        };
        _session.ManualSync.Changed += OnSynced;
        _ready = true;
    }

    /// <summary>The window is replaced (language change): stop listening to the session's events.</summary>
    public void Detach() => _session.ManualSync.Changed -= OnSynced;

    private void OnSynced()
    {
        if (_all)
        {
            ShowAllPending();
        }
    }

    private void ListSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => KeepListWidth();

    /// <summary>Remembers the width of the file list for this PC (settings.json).</summary>
    internal void KeepListWidth()
    {
        _session.Settings.ReviewListWidth = Math.Round(ListColumn.ActualWidth);
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Review", "Width of the file list not saved: " + ex.Message);
        }
    }

    public async void OnShown()
    {
        // the view "Simple" shows the sample only: no switch, and an open "all analysed files" goes back to the sample
        var simple = _session.View == AppView.Simple;
        ModeSwitch.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        if (simple && ModeAll.IsChecked == true)
        {
            ModeSample.IsChecked = true; // Mode_Changed shows the sample
            return;
        }
        if (_loading)
        {
            return;
        }
        _loading = true;
        try
        {
            bool all;
            do
            {
                all = _all;
                await (all ? LoadAllAsync() : LoadAsync());
            }
            while (all != _all); // switched while loading: show the other one
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The vocabulary in effect (without blocked terms and switched-off areas), applied to the catalog first: a
    /// block or a switched-off area elsewhere drops those tags before anything is shown or measured. Off the UI thread.</summary>
    private static Vocabulary? ApplyVocabulary(Catalog c, AppContextInfo? ctx, AppLog log)
    {
        try
        {
            var vocab = ctx?.LoadVocabulary();
            if (vocab is not null && ctx is not null)
            {
                VocabularyChanges.Apply(c, vocab, ctx.CreatePipeline(vocab).Version, DateTimeOffset.UtcNow, log);
            }
            return vocab;
        }
        catch (Exception e) when (e is ConfigException or IOException or System.Text.Json.JsonException)
        {
            log.Warn("Review", "Vocabulary not readable (missing tags without suggestions): " + e.Message);
            return null;
        }
    }

    private void UseVocabulary(Vocabulary? vocab)
    {
        _vocab = vocab;
        _terms = vocab is null ? [] : ReviewInput.Terms(vocab);
        MissingInput.ItemsSource = _terms;
    }

    /// <summary>Sample or every analysed file (the switch under the title); the sample's assistant stays as it was.</summary>
    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return; // IsChecked of the XAML while the page is built
        }
        var all = ModeAll.IsChecked == true;
        if (all == _all)
        {
            return;
        }
        _all = all;
        if (all)
        {
            _assistantWasOpen = AssistantArea.Visibility == Visibility.Visible;
            AssistantArea.Visibility = StatsBox.Visibility = EmptyBox.Visibility = Visibility.Collapsed;
            Subtitle.Text = Strings.Review_AllSubtitle;
        }
        else
        {
            AllBox.Visibility = AllEmptyBox.Visibility = Visibility.Collapsed;
            AssistantArea.Visibility = _assistantWasOpen ? Visibility.Visible : Visibility.Collapsed;
            ShowSubtitle();
        }
        OnShown();
    }

    /// <summary>Option "all analysed files": every analysed file of the folder selection, in path order, with its sentence.</summary>
    private async Task LoadAllAsync()
    {
        try
        {
            var ctx = _session.Context;
            var log = _session.Log;
            var version = ctx?.DescriptionVersion;
            var (items, vocab, measured, sentences, judged, own, waiting, rejected) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var vocab = ApplyVocabulary(c, ctx, log);
                var files = ctx is null ? c.Files() : RunController.InSelection(c, ctx.Config);
                var items = ReviewScope.Items(c, files);
                var ids = items.Select(i => i.File.Id).ToList();
                var sentences = version is null ? new Dictionary<long, string>() : c.CurrentDescriptions(ids, version);
                // the user's own sentences stand for their files (no sentence part while the descriptions are off)
                var own = version is null ? new Dictionary<long, string>() : c.OwnDescriptions(ids);
                var waiting = version is null ? [] : c.PendingOwnDescriptions().Select(p => p.File).ToHashSet();
                return (items, vocab, c.MeasuredTrialIds(), sentences, c.DescriptionReviews(ids), own, waiting, c.RejectedCandidates(ids));
            });
            UseVocabulary(vocab);
            _measured = measured;
            var selected = Current?.File.Id;
            var models = sentences.Where(s => s.Value.Length > 0).ToDictionary();
            _allSentences = models.ToDictionary();
            foreach (var (id, text) in own)
            {
                _allSentences[id] = text; // the search finds the sentence shown
            }
            _allRows = [.. items.Select(i =>
            {
                var sentence = models.GetValueOrDefault(i.File.Id);
                var judgement = sentence is not null && judged.TryGetValue(i.File.Id, out var seen) && seen.Text == sentence ? seen : ((string, bool)?)null;
                return new ReviewRow(i.File, i.Result, i.Wrong, i.Missing, i.Reviewed)
                {
                    CheckOnly = true, Sentence = sentence, SentenceJudged = judgement is not null, SentenceWrong = judgement?.Item2 == true,
                    OwnSentence = own.GetValueOrDefault(i.File.Id), OwnWaiting = waiting.Contains(i.File.Id),
                    Gone = i.Gone, Rejected = rejected.GetValueOrDefault(i.File.Id) ?? [],
                };
            })];
            StatsBox.Visibility = EmptyBox.Visibility = AssistantArea.Visibility = Visibility.Collapsed;
            FillFilters();
            ShowAllRows(selected);
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            AllBox.Visibility = MainArea.Visibility = Visibility.Collapsed;
            AllEmptyBox.Visibility = Visibility.Visible;
            AllEmptyText.Text = Strings.Review_DbUnreadable; // the details are in the log
            _session.Log.Error("Review", "Database not readable", e);
        }
    }

    /// <summary>
    /// The folders and terms of all analysed files, after "all terms" the files without a tag; a filter chosen before
    /// stays if it is still there (the overview's link asks for the files without a tag, <see cref="ShowSection"/>).
    /// </summary>
    private void FillFilters()
    {
        var folder = (FolderFilter.SelectedItem as ReviewFilterChoice)?.Value;
        var chosen = TermFilter.SelectedItem as ReviewFilterChoice;
        var withoutTags = _wantWithoutTags || chosen?.WithoutTags == true;
        _wantWithoutTags = false;
        var items = _allRows.Select(r => r.ToItem()).ToList();
        static string Counted(string name, int files) => string.Format(CultureInfo.CurrentCulture, "{0} ({1:N0})", name, files);
        List<ReviewFilterChoice> folders = [new(null, Strings.Review_FilterAllFolders),
            .. ReviewScope.Folders(items).Select(f => new ReviewFilterChoice(f.Folder, Counted(f.Folder, f.Files)))];
        var untagged = new ReviewFilterChoice(null, Counted(Strings.Review_FilterNoTags, ReviewScope.WithoutTags(items).Count), WithoutTags: true);
        List<ReviewFilterChoice> terms = [new(null, Strings.Review_FilterAllTerms), untagged,
            .. ReviewScope.Terms(items).Select(t => new ReviewFilterChoice(t.Term, Counted(t.Term, t.Files)))];
        _fillingFilters = true;
        try
        {
            FolderFilter.ItemsSource = folders;
            FolderFilter.SelectedItem = folders.Find(f => f.Value == folder) ?? folders[0];
            TermFilter.ItemsSource = terms;
            TermFilter.SelectedItem = withoutTags ? untagged
                : terms.Find(t => !t.WithoutTags && t.Value is not null && string.Equals(t.Value, chosen?.Value, StringComparison.OrdinalIgnoreCase)) ?? terms[0];
        }
        finally
        {
            _fillingFilters = false;
        }
    }

    /// <summary>The next filling of the filters chooses "without tags" (set by <see cref="ShowSection"/> before the rows are there).</summary>
    private bool _wantWithoutTags;

    /// <summary>A search typed and not applied yet (the page bench waits for none instead of a fixed time).</summary>
    internal bool SearchPending => _searchDelay.IsEnabled;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_fillingFilters && _all)
        {
            ShowAllRows(Current?.File.Id);
        }
    }

    /// <summary>The files the filters and the search let through; the file shown before stays if it is among them, else the first unchecked.</summary>
    private void ShowAllRows(long? selected)
    {
        _searchDelay.Stop(); // applied now
        var folder = (FolderFilter.SelectedItem as ReviewFilterChoice)?.Value;
        var choice = TermFilter.SelectedItem as ReviewFilterChoice;
        var filtered = choice?.WithoutTags == true
            ? ReviewScope.WithoutTags(ReviewScope.Filter(_allRows.Select(r => r.ToItem()), folder, null))
            : ReviewScope.Filter(_allRows.Select(r => r.ToItem()), folder, choice?.Value);
        var keep = ReviewScope.Search(filtered, _allSentences, ReviewScope.Words(SearchBox.Text)).Select(i => i.File.Id).ToHashSet();
        _rows = [.. _allRows.Where(r => keep.Contains(r.File.Id))];
        FileList.SelectedItem = null; // a new list - select afresh instead of letting WPF carry the selection over
        FileList.ItemsSource = _rows;
        var none = _allRows.Count == 0;
        var empty = _rows.Count == 0;
        AllBox.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        AllEmptyBox.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AllEmptyText.Text = none ? Strings.Review_AllNone : Strings.Review_AllNoMatch;
        MainArea.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!empty)
        {
            var start = _rows.FindIndex(r => r.File.Id == selected);
            FileList.SelectedIndex = start >= 0 ? start : Math.Max(0, _rows.FindIndex(r => !r.Reviewed));
        }
        ShowAllStats();
    }

    /// <summary>Figures of the shown files (checked, marked wrong, added) - no error rate, that is the sample's.</summary>
    private void ShowAllStats()
    {
        var s = ReviewScope.Stats([.. _rows.Select(r => r.ToItem())]);
        AllChecked.Text = string.Format(CultureInfo.CurrentCulture, "{0:N0} / {1:N0}", s.Checked, s.Files);
        AllWrong.Text = s.Wrong.ToString("N0", CultureInfo.CurrentCulture);
        AllAdded.Text = s.Added.ToString("N0", CultureInfo.CurrentCulture);
        ShowAllPending();
    }

    /// <summary>Changes the automatic sync could not bring to Nextcloud yet (it tries again by itself).</summary>
    private void ShowAllPending()
    {
        var n = (_session.ManualSync.Pending ?? 0) + (_session.ManualSync.PendingRemovals ?? 0);
        AllPending.Text = n == 0 ? "" : L10n.Plural(n, Strings.Review_AllPending_One, Strings.Review_AllPending_Other);
        AllPending.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task LoadAsync()
    {
        try
        {
            var ctx = _session.Context;
            var log = _session.Log;
            var limit = _session.ErrorLimit;
            var version = ctx?.DescriptionVersion;
            var (items, hasTrial, vocab, gateOverride, trialRound, rawRound, sentences, judged, sentenceStats) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var vocab = ApplyVocabulary(c, ctx, log);
                var round = c.TrialRound();
                var raw = round > 0 && round == c.RawTrialRound(); // a RAW review round: decides only about RAW, no "start anyway"
                var items = c.ReviewItems(c.TrialFiles());
                // the sentences belong to the main sample (their own release); a RAW round shows only tags
                var ids = items.Select(i => i.File.Id).ToList();
                var sentences = version is null || raw ? new Dictionary<long, string>() : c.CurrentDescriptions(ids, version);
                var stats = version is null || raw ? null : DescriptionReviewStats.Of(c, limit, version);
                return (items, c.HasTrial(), vocab, round > 0 && !raw ? c.GateOverrideOf(round) : null, round, raw, sentences, c.DescriptionReviews(ids), stats);
            });
            UseVocabulary(vocab);
            _override = gateOverride;
            _round = trialRound;
            _rawRound = rawRound;
            _sentences = sentenceStats is { ToReview: > 0 } ? sentenceStats : null;
            AllBox.Visibility = AllEmptyBox.Visibility = Visibility.Collapsed;
            var selected = (FileList.SelectedItem as ReviewRow)?.File.Id;
            _rows = [.. items.Select(i =>
            {
                var sentence = sentences.TryGetValue(i.File.Id, out var t) && t.Length > 0 ? t : null;
                var judgement = sentence is not null && judged.TryGetValue(i.File.Id, out var j) && j.Text == sentence ? j : ((string, bool)?)null;
                return new ReviewRow(i.File, i.Result, i.Wrong, i.Missing, i.Reviewed)
                {
                    Seen = i.Seen, Held = i.Held, Sentence = sentence, SentenceJudged = judgement is not null, SentenceWrong = judgement?.Item2 == true,
                };
            })];
            var empty = _rows.Count == 0;
            EmptyBox.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            StatsBox.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            // an open solution assistant stays in place of the file view when the page loads again (back from another
            // page) - not both on top of each other (layout.ps1)
            MainArea.Visibility = empty || AssistantArea.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (empty)
            {
                AssistantArea.Visibility = Visibility.Collapsed;
                EmptyText.Text = !hasTrial
                    ? L10n.Format(Strings.Review_EmptyText, _session.ErrorLimit.Text())
                    : Strings.Review_EmptyNoneDone;
                return;
            }
            FileList.ItemsSource = _rows;
            var start = _rows.FindIndex(r => r.File.Id == selected);
            FileList.SelectedIndex = start >= 0 ? start : Math.Max(0, _rows.FindIndex(r => r.Open));
            ShowStats();
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            EmptyBox.Visibility = Visibility.Visible;
            StatsBox.Visibility = MainArea.Visibility = AssistantArea.Visibility = Visibility.Collapsed;
            EmptyText.Text = Strings.Review_DbUnreadable; // the details are in the log
            _session.Log.Error("Review", "Database not readable", e);
        }
    }

    private ReviewRow? Current => FileList.SelectedItem as ReviewRow;

    private void ShowStats()
    {
        if (_all)
        {
            ShowAllStats(); // no measurement, no release: that is the sample's
            return;
        }
        var s = ReviewStats.From([.. _rows.Select(r => r.ToItem())], _session.ErrorLimit);
        RateTarget.Text = L10n.Format(_rawRound ? Strings.Review_RawRateTarget : Strings.Review_RateTarget, s.Limit.Text());
        StatReviewed.Text = $"{s.Reviewed} / {s.ToReview}";
        StatReviewedLabel.Text = s.WithoutTags > 0 ? L10n.Format(Strings.Review_FilesReviewedOptional, s.WithoutTags) : Strings.Review_FilesReviewed;
        StatWrong.Text = $"{s.Wrong} / {s.Tags}";
        StatRate.Text = s.ErrorRate is { } rate ? _session.Rate(rate) : "–"; // never rounded across the chosen limit
        var release = new ReleaseState(s, _override);
        var passed = release.Released;
        GateIcon.Data = (Geometry)FindResource(passed ? "IconCheck" : "IconLock");
        GateIcon.Stroke = (Brush)FindResource(s.Passed ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        // the message box of the release: green when the sample passed (or was started anyway), yellow when it is fully
        // reviewed and failed, neutral while files are still to review
        GateBox.Style = (Style)FindResource(passed || (_rawRound && s.Passed) ? "SuccessBox" : s.Complete ? "CautionBox" : "InfoBox");
        UploadButton.Visibility = passed ? Visibility.Visible : Visibility.Collapsed;
        var remaining = L10n.Plural(s.ToReview - s.Reviewed, Strings.Review_GateRemaining_One, Strings.Review_GateRemaining_Other);
        if (_rawRound)
        {
            // This round decides only whether RAW files join the full run - no solution assistant, no "start anyway"
            GateText.Text = s.Passed ? L10n.Format(Strings.Review_RawPassed, _session.Rate(s.ErrorRate ?? 0), s.Limit.Text())
                : s.Complete ? L10n.Format(Strings.Review_RawFailed, _session.Rate(s.ErrorRate ?? 0), s.Limit.Text())
                : remaining;
            AssistantToggle.Visibility = Visibility.Collapsed;
            SetAssistantOpen(false);
        }
        else
        {
            GateText.Text = s.Passed ? Strings.Review_GatePassed
                : release.OverrideValid ? L10n.Format(Strings.Review_GateOverride, _session.Rate(_override!.ErrorRate))
                : s.Complete ? Strings.Review_GateComplete
                : remaining;
            ShowAssistant(release, s);
        }
        WrongTerms.Visibility = s.WrongTerms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        WrongTerms.Text = L10n.Format(Strings.Review_WrongTerms, string.Join(", ", s.WrongTerms.Select(t => t.Total > 1 ? L10n.Format(Strings.Review_WrongTermCount, t.Tag, t.Wrong, t.Total) : t.Tag)));
        MissingTerms.Visibility = s.MissingTerms.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        MissingTerms.Text = L10n.Format(Strings.Review_MissingTerms, string.Join(", ", s.MissingTerms.Select(t => t.Count > 1 ? $"{t.Tag} ({t.Count}×)" : t.Tag)));
        // Files the release keeps although a vocabulary change brought them new tags since the user's look
        HeldHint.Visibility = s.Held == 0 ? Visibility.Collapsed : Visibility.Visible;
        HeldHint.Text = L10n.Plural(s.Held, Strings.Review_Held_One, Strings.Review_Held_Other);
        ShowSentenceStats();

        if (s.Complete && !_completeLogged)
        {
            _completeLogged = true;
            _session.Log.Info("Review", $"Review complete: {s.Wrong} of {s.Tags} tags wrong ({ReviewStats.FormatRate(s.ErrorRate ?? 0, true, s.Limit, english: true)}) in {s.Reviewed} files" +
                (s.WrongTerms.Count > 0 ? " - wrong: " + string.Join(", ", s.WrongTerms.Select(t => $"{t.Tag} {t.Wrong}/{t.Total}")) : "") +
                (s.MissingTerms.Count > 0 ? " - missing: " + string.Join(", ", s.MissingTerms.Select(t => $"{t.Tag} {t.Count}")) : ""));
        }
    }

    /// <summary>The sentences' own measurement and release, one line under the tags' (none in a RAW round or without sentences).</summary>
    private void ShowSentenceStats()
    {
        ShowSubtitle();
        SentenceGate.Visibility = _sentences is null ? Visibility.Collapsed : Visibility.Visible;
        if (_sentences is not { } d)
        {
            return;
        }
        SentenceGate.Text = !d.Complete
            ? L10n.Format(Strings.Review_SentencesOpen, d.Reviewed, d.ToReview, d.Wrong)
            : L10n.Format(d.Passed ? Strings.Review_SentencesPassed : Strings.Review_SentencesFailed, d.Wrong, d.ToReview,
                _session.Rate(d.ErrorRate ?? 0), d.Limit.Text());
    }

    /// <summary>What to click on the sample: tags and the description, or only tags where the files have no sentence to judge.</summary>
    private void ShowSubtitle()
    {
        if (!_all)
        {
            Subtitle.Text = _sentences is null ? Strings.Review_SubtitleTags : Strings.Review_Subtitle;
        }
    }

    /// <summary>
    /// Puts the reviewed tags on the server. The plan is shown first (counts only) and needs a "Ja". The rules live in
    /// <see cref="TagUploader"/> (gate, rejected tags never, missing tags as manual, only own AI tags are removed).
    /// </summary>
    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            return;
        }
        string? token;
        try
        {
            token = _session.Vault.Load(ctx.Account.Url);
        }
        catch (CredentialException ex) // Windows credential store not readable - a message, no crash
        {
            ShowUploadInfo(Strings.Review_TokenUnreadable);
            _session.Log.Warn("Upload", "Token not readable: " + ex.Message);
            return;
        }
        if (token is null)
        {
            ShowUploadInfo(Strings.Review_NoToken);
            return;
        }
        // no analysis run (it uploads too) and no removal at the same time
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Upload)));
        if (reservation is null)
        {
            ShowUploadInfo(_session.Runs.Reserved is { } other ? "✗ " + L10n.Format(Strings.Common_PleaseWait, other.Ui)
                : Strings.Review_RunGoing);
            return;
        }
        var limit = _session.ErrorLimit;
        UploadButton.IsEnabled = false;
        ShowUploadInfo(Strings.Review_Comparing);
        await Task.WhenAny(_writes); // a mark set a moment ago is in the catalog before the plan reads it
        try
        {
            var plan = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = new ServerClient(ctx.Account.Url, token);
                return await ctx.CreateUploader(c, client, limit).PlanAsync();
            });
            if (plan.NothingToDo)
            {
                ShowUploadInfo(Strings.Review_NothingToUpload + NotOnServerNote(plan.NotOnServer.Count));
                return;
            }
            // the question is about tags; texts and descriptions alone go up without one (released already, shown in the result)
            if (plan.Files > 0)
            {
                var text = L10n.Format(Strings.Review_UploadQuestion, L10n.Plural(plan.AddAi, Strings.Common_AiTags_One, Strings.Common_AiTags_Other),
                    L10n.Plural(plan.AddManual, Strings.Common_ManualTags_One, Strings.Common_ManualTags_Other), L10n.Plural(plan.Files, Strings.Common_Files_One, Strings.Common_Files_Other));
                if (plan.RemoveAi > 0)
                {
                    text += "\n\n" + L10n.Format(Strings.Review_UploadRemove, plan.RemoveAi);
                }
                if (plan.Texts > 0)
                {
                    text += "\n\n" + L10n.Format(Strings.Review_UploadTexts, L10n.Plural(plan.Texts, Strings.Common_ImageTexts_One, Strings.Common_ImageTexts_Other));
                }
                if (plan.Descriptions > 0)
                {
                    text += "\n\n" + L10n.Format(Strings.Review_UploadDescriptions, L10n.Plural(plan.Descriptions, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other));
                }
                text += "\n\n" + Strings.Review_UploadRules + NotOnServerNote(plan.NotOnServer.Count);
                if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Review_UploadTitle, text, Strings.Dialog_Upload))
                {
                    ShowUploadInfo(Strings.Review_NothingUploaded);
                    return;
                }
            }
            ShowUploadInfo(Strings.Review_Uploading);
            var s = await Task.Run(async () =>
            {
                using var gate = await TagServerLock.EnterAsync(); // no change on the files page in between
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = new ServerClient(ctx.Account.Url, token);
                return await ctx.CreateUploader(c, client, limit).ExecuteAsync(plan, DateTimeOffset.UtcNow);
            });
            var summary = L10n.Format(Strings.Review_UploadSummary, L10n.Plural(s.AddedAi, Strings.Common_AiTags_One, Strings.Common_AiTags_Other),
                L10n.Plural(s.AddedManual, Strings.Common_ManualTags_One, Strings.Common_ManualTags_Other), s.Removed, L10n.Plural(s.Files, Strings.Common_Files_One, Strings.Common_Files_Other)) +
                          (s.Texts > 0 ? L10n.Format(Strings.Review_UploadTextsDone, L10n.Plural(s.Texts, Strings.Common_ImageTexts_One, Strings.Common_ImageTexts_Other)) : "") +
                          (s.Descriptions > 0 ? L10n.Format(Strings.Review_UploadTextsDone, L10n.Plural(s.Descriptions, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other)) : "") +
                          (s.GoneByUser > 0 ? L10n.Format(Strings.Review_UploadGone, s.GoneByUser) : "") +
                          (s.Errors > 0 ? L10n.Format(Strings.Review_UploadRejected, s.Errors) : "");
            _session.Log.Info("Upload", $"{s.AddedAi} AI tags and {s.AddedManual} manual tags uploaded, {s.Removed} removed ({s.Files} files), {s.Texts} image texts and {s.Descriptions} descriptions updated, " +
                $"{s.GoneByUser} deleted by the user, {s.Errors} rejected; {s.NotOnServer} files not on the server" +
                (s.TextsUnsupported ? "; image texts not uploaded (server app older than 0.4.0)" : "") +
                (s.DescriptionsUnsupported ? "; descriptions not uploaded (server app older than 0.6.0)" : ""));
            ShowUploadInfo((s.Errors > 0 ? "⚠ " : "✓ ") + summary + "." + NotOnServerNote(s.NotOnServer) +
                           (s.TextsUnsupported ? Strings.Common_TextsOldServer : "") +
                           (s.DescriptionsUnsupported ? Strings.Common_DescriptionsOldServer : "") + " " + Strings.Review_UploadSearch);
        }
        catch (UploadLockedException locked)
        {
            ShowUploadInfo("✗ " + locked.Text.Ui);
        }
        catch (ServerAuthException)
        {
            ShowUploadInfo(Strings.Review_TokenRejected);
            _session.Log.Warn("Upload", "Token rejected (401)");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ShowUploadInfo(Strings.Review_ServerUnreachable);
            _session.Log.Error("Upload", "Server not reachable", ex);
        }
        // An unexpected server answer (JSON, missing field, duplicate id) ends the upload with a message; its English
        // details go to the log only (no exception texts in the window)
        catch (Exception ex) when (ex is ServerApiException or IOException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException
                                       or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException)
        {
            ShowUploadInfo(Strings.Review_UploadFailed);
            _session.Log.Error("Upload", "Upload failed", ex);
        }
        finally
        {
            UploadButton.IsEnabled = true;
        }
    }

    private static string NotOnServerNote(int n) =>
        n == 0 ? "" : " " + L10n.Plural(n, Strings.Review_NotOnServer_One, Strings.Review_NotOnServer_Other);

    private void ShowUploadInfo(string text)
    {
        UploadInfo.Text = text;
        UploadInfo.Visibility = Visibility.Visible;
    }

    private async void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Current is not { } row)
        {
            return;
        }
        FileList.ScrollIntoView(row);
        var index = _rows.IndexOf(row);
        Position.Text = L10n.Format(row.Open ? Strings.Review_Position : Strings.Review_PositionReviewed, index + 1, _rows.Count);
        PrevButton.IsEnabled = index > 0;
        FileName.Text = row.Name;
        SampleHint.Visibility = _all && _measured.Contains(row.File.Id) ? Visibility.Visible : Visibility.Collapsed;
        var type = row.File.Kind == MediaKind.Video ? L10n.Format(Strings.Review_TypeVideo, AnalysisRunner.VideoFrameCount) : Strings.Review_TypeImage;
        FileMeta.Text = L10n.Format(Strings.Review_Meta, type, row.Result.ImageType ?? Strings.Review_TypeUnclear, row.Path);
        FileMeta.ToolTip = row.Path;
        OcrText.Text = row.Result.Text is { } t ? L10n.Format(Strings.Review_ReadText, t.ReplaceLineEndings(" / ")) : "";
        OcrText.ToolTip = row.Result.Text is null ? null : OcrText.Text; // two lines at most on the page, the whole text here
        OcrText.Visibility = row.Result.Text is null ? Visibility.Collapsed : Visibility.Visible;
        BuildChips(row);
        MissingInput.Text = "";
        MissingInfo.Text = "";

        FrameView.ItemsSource = null;
        FrameInfo.Text = Strings.Review_LoadingPreview;
        var (frames, error) = await FramesAsync(row.File);
        if (Current != row)
        {
            return; // the user moved on meanwhile
        }
        FrameView.ItemsSource = PreviewFrame.Of(frames);
        FrameInfo.Text = error is null ? "" : L10n.Format(Strings.Review_NoPreview, error);
        if (index + 1 < _rows.Count)
        {
            _ = FramesAsync(_rows[index + 1].File); // prefetch
        }
    }

    private void BuildChips(ReviewRow row)
    {
        TagPanel.Children.Clear();
        var n = 0;
        foreach (var tag in row.Result.Tags)
        {
            n++;
            var chip = new ToggleButton
            {
                Content = tag,
                Tag = row.Seen.Count > 0 && !row.Seen.Contains(tag) ? Strings.Review_New : null,
                IsChecked = row.Wrong.Contains(tag),
                Style = (Style)FindResource("TagChip"),
                ToolTip = Strings.Review_ChipTip,
            };
            System.Windows.Automation.AutomationProperties.SetName(chip, tag);
            System.Windows.Automation.AutomationProperties.SetAutomationId(chip, "Tag" + n.ToString(CultureInfo.InvariantCulture));
            if (row.Seen.Count > 0 && !row.Seen.Contains(tag))
            {
                System.Windows.Automation.AutomationProperties.SetItemStatus(chip, Strings.Review_New); // also for screen readers
            }
            // Checked/Unchecked (not Click): one path for mouse, Space and UI Automation.
            chip.Checked += async (_, _) => await SetWrongAsync(row, tag, true);
            chip.Unchecked += async (_, _) => await SetWrongAsync(row, tag, false);
            TagPanel.Children.Add(chip);
        }
        BuildMissing(row);
        BuildSentence(row);
    }

    /// <summary>
    /// The file's sentence under its tags: a click marks it wrong, like a tag; it has its own error rate (from the
    /// sample only - in the option "all analysed files" a mark there counts only for a file of the sample). In that option
    /// (view "Alle Funktionen", switch "Eigene Beschreibungen" on) also "Bearbeiten", and the user's own sentence instead of the
    /// models'; the sample shows the models' sentence only - it measures them.
    /// </summary>
    private void BuildSentence(ReviewRow row, string? info = null)
    {
        _sentenceRow = row;
        var ctx = _session.Context;
        var editable = row.CheckOnly && _session.View == AppView.All && ctx is { DescriptionVersion: not null } && ctx.Config.Analysis.OwnDescriptions;
        SentenceHost.Show(row.CheckOnly && row.OwnSentence is { } own
                ? new SentenceView(own, Own: true, Markable: false, Wrong: false, editable, row.OwnWaiting, _session.ManualSync.OwnDescriptionsNeedServerApp)
            : row.Sentence is { } text ? new SentenceView(text, Own: false, Markable: true, row.SentenceWrong, editable)
            : null, info);
    }

    /// <summary>The row whose sentence the panel shows (its events save for this file).</summary>
    private ReviewRow? _sentenceRow;

    private Task SentenceWrongAsync(bool wrong) => _sentenceRow is { } row ? SetSentenceWrongAsync(row, wrong) : Task.CompletedTask;

    /// <summary>"Übernehmen": the user's own sentence for the file, sent to Nextcloud at once (or later automatically).</summary>
    private Task SaveOwnSentenceAsync(string text) => _sentenceRow is { } row ? InOrder(() => ChangeOwnSentenceAsync(row, text)) : Task.CompletedTask;

    /// <summary>"Beschreibung der KI verwenden": the own sentence goes, here and in Nextcloud; the models' follows with the next run.</summary>
    private Task UseModelSentenceAsync() => _sentenceRow is { } row ? InOrder(() => ChangeOwnSentenceAsync(row, null)) : Task.CompletedTask;

    private async Task ChangeOwnSentenceAsync(ReviewRow row, string? text)
    {
        try
        {
            await OwnSentences.SaveAsync(_session, row.File.Id, text, "Review");
            row.OwnSentence = text;
            row.OwnWaiting = text is not null;
            _allSentences.Remove(row.File.Id);
            if ((text ?? row.Sentence) is { } shown)
            {
                _allSentences[row.File.Id] = shown;
            }
            var info = "✓ " + (text is null ? Strings.Sentence_UsingModel : Strings.Sentence_Saved);
            BuildSentence(row, info);
            await _session.ManualSync.RunAsync(); // to Nextcloud now (or later automatically)
            if (row == _sentenceRow && text is not null)
            {
                row.OwnWaiting = await OwnSentences.WaitingAsync(row.File.Id);
                BuildSentence(row, info);
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Review", "Own sentence not saved", e);
            BuildSentence(row, "✗ " + Strings.Common_NotSaved); // the stored state again
        }
    }

    private Task SetSentenceWrongAsync(ReviewRow row, bool wrong) => InOrder(() => SaveSentenceAsync(row, wrong));

    private async Task SaveSentenceAsync(ReviewRow row, bool wrong)
    {
        if (row.Sentence is not { } text || _session.Context is not { } ctx)
        {
            return;
        }
        var limit = _session.ErrorLimit;
        var version = ctx.DescriptionVersion;
        try
        {
            _sentences = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                c.SetDescriptionReview(row.File.Id, text, wrong, DateTimeOffset.UtcNow);
                return DescriptionReviewStats.Of(c, limit, version);
            });
            row.SentenceWrong = wrong;
            row.SentenceJudged = true;
            row.Changed();
            ShowStats();
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Review", "Mark of the description not saved", e);
            BuildSentence(row); // show the stored state again
        }
    }

    /// <summary>The tags entered as missing follow the tags of the AI in the same row of chips (one row less,
    /// more room for the preview).</summary>
    private void BuildMissing(ReviewRow row)
    {
        NoTags.Visibility = row.Result.Tags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var old in TagPanel.Children.OfType<Button>().ToList())
        {
            TagPanel.Children.Remove(old); // the missing chips (the AI's tags are toggle buttons)
        }
        var n = 0;
        foreach (var tag in row.Missing)
        {
            n++;
            var chip = new Button { Content = tag, Style = (Style)FindResource("MissingChip"), ToolTip = Strings.Review_MissingChipTip };
            System.Windows.Automation.AutomationProperties.SetName(chip, tag);
            System.Windows.Automation.AutomationProperties.SetAutomationId(chip, "Missing" + n.ToString(CultureInfo.InvariantCulture));
            chip.Click += async (_, _) => await SetMissingAsync(row, tag, false);
            TagPanel.Children.Add(chip);
        }
        BuildSuggestions(row);
    }

    /// <summary>
    /// Option "all analysed files" only (the sample is measured as the models tagged it): proposals the AI rejected
    /// (<see cref="TagSuggestions"/>); a click adds one as a tag entered as missing, like "Fehlt ein Tag?".
    /// </summary>
    private void BuildSuggestions(ReviewRow row)
    {
        SuggestionPanel.Children.Clear();
        var tags = _all && row.CheckOnly && _vocab is { } vocab ? TagSuggestions.For(row.Rejected, vocab, row.Wrong, row.Result.Tags.Concat(row.Missing)) : [];
        SuggestionBox.Visibility = tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var n = 0;
        foreach (var tag in tags)
        {
            n++;
            var chip = new Button { Content = tag, Style = (Style)FindResource("SuggestionChip"), ToolTip = L10n.Format(Strings.Review_SuggestionTip, tag) };
            System.Windows.Automation.AutomationProperties.SetName(chip, tag);
            System.Windows.Automation.AutomationProperties.SetAutomationId(chip, "Suggestion" + n.ToString(CultureInfo.InvariantCulture));
            chip.Click += async (_, _) => await SetMissingAsync(row, tag, true);
            SuggestionPanel.Children.Add(chip);
        }
    }

    private async void AddMissing_Click(object sender, RoutedEventArgs e) => await AddMissingAsync();

    private async Task AddMissingAsync()
    {
        if (Current is not { } row)
        {
            return;
        }
        var typed = MissingInput.Text;
        if (string.IsNullOrWhiteSpace(typed))
        {
            return;
        }
        if ((_vocab is null ? ReviewInput.NormalizeMissing(typed, _terms) : ReviewInput.NormalizeMissing(typed, _vocab)) is not { } tag)
        {
            MissingInfo.Text = L10n.Format(Strings.Review_InvalidTag, typed.Trim(), Vocabulary.MaxLength);
            return;
        }
        if (row.Result.Tags.Contains(tag))
        {
            MissingInfo.Text = L10n.Format(Strings.Review_AlreadyAssigned, tag);
            return;
        }
        if (row.Missing.Contains(tag))
        {
            MissingInfo.Text = L10n.Format(Strings.Review_AlreadyEntered, tag);
            return;
        }
        MissingInfo.Text = "";
        if (await SetMissingAsync(row, tag, true))
        {
            MissingInput.Text = "";
            MissingInfo.Text = _terms.Count > 0 && !_terms.Contains(tag) ? L10n.Format(Strings.Review_NotInVocabulary, tag) : "";
        }
    }

    private async Task<bool> SetMissingAsync(ReviewRow row, string tag, bool missing)
    {
        var saved = false;
        await InOrder(async () => saved = await SaveMissingAsync(row, tag, missing));
        return saved;
    }

    private async Task<bool> SaveMissingAsync(ReviewRow row, string tag, bool missing)
    {
        try
        {
            await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                c.SetMissing(row.File.Id, tag, missing, DateTimeOffset.UtcNow);
            });
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            _session.Log.Error("Review", "Missing tag not saved", e);
            MissingInfo.Text = Strings.Common_NotSaved;
            return false;
        }
        if (missing)
        {
            row.Missing.Add(tag);
        }
        else
        {
            row.Missing.Remove(tag);
        }
        row.Changed();
        if (Current == row)
        {
            BuildMissing(row);
        }
        ShowStats();
        return true;
    }

    private Task SetWrongAsync(ReviewRow row, string tag, bool wrong) => InOrder(() => SaveWrongAsync(row, tag, wrong));

    private async Task SaveWrongAsync(ReviewRow row, string tag, bool wrong)
    {
        try
        {
            await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                c.SetWrong(row.File.Id, tag, wrong, DateTimeOffset.UtcNow);
            });
            if (wrong)
            {
                row.Wrong.Add(tag);
            }
            else
            {
                row.Wrong.Remove(tag);
            }
            row.Changed();
            ShowStats();
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Review", "Mark not saved", e);
            BuildChips(row); // show the stored state again
        }
    }

    private async void Next_Click(object sender, RoutedEventArgs e) => await ReviewedAndNextAsync();

    private async Task ReviewedAndNextAsync()
    {
        if (Current is not { } row)
        {
            return;
        }
        var all = _all;
        var limit = _session.ErrorLimit;
        var version = _session.Context?.DescriptionVersion;
        DescriptionReviewStats? sentences = null;
        try
        {
            // behind the marks of this file: "reviewed" stores the tags seen, the marks must be in before. Option "all
            // analysed files": checked only - never a review of the sample. The sentence shown counts as judged as it
            // stands (marked wrong or not).
            await InOrder(() => Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                if (all)
                {
                    c.MarkChecked(row.File.Id, DateTimeOffset.UtcNow);
                }
                else
                {
                    c.MarkReviewed(row.File.Id, DateTimeOffset.UtcNow);
                    if (row.Sentence is { } text && version is not null)
                    {
                        c.SetDescriptionReview(row.File.Id, text, row.SentenceWrong, DateTimeOffset.UtcNow);
                        sentences = DescriptionReviewStats.Of(c, limit, version);
                    }
                }
            }));
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Review", "Review not saved", ex);
            FrameInfo.Text = Strings.Common_NotSaved;
            return;
        }
        row.Reviewed = true;
        if (sentences is not null)
        {
            row.SentenceJudged = true;
            _sentences = sentences;
        }
        row.Changed();
        ShowStats();
        if (all)
        {
            // the file's marks are meant now: tags marked wrong come off Nextcloud, added ones go up (both also later
            // by themselves, ManualTagSync)
            _ = _session.ManualSync.RunAsync();
        }
        var index = _rows.IndexOf(row);
        var next = _rows.FindIndex(index + 1, r => r.Open);
        if (next < 0)
        {
            next = _rows.FindIndex(r => r.Open);
        }
        if (next >= 0)
        {
            FileList.SelectedIndex = next;
        }
        else
        {
            Position.Text = L10n.Format(Strings.Review_PositionAllDone, index + 1, _rows.Count);
        }
    }

    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedIndex > 0)
        {
            FileList.SelectedIndex--;
        }
    }

    /// <summary>Enter in the field of a missing tag adds it, like "Hinzufügen" (the page itself has no keys).</summary>
    private async void MissingInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await AddMissingAsync();
        }
    }

    /// <summary>Decodes the frames off the UI thread; a few recent files stay cached (also while still loading).</summary>
    private Task<(IReadOnlyList<BitmapSource>? Frames, string? Error)> FramesAsync(CatalogFile file) => _previews.Get(file);
}

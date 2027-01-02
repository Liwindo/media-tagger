using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>A row with a box to tick (page of suggestions); ticking it tells the page (<see cref="INotifyPropertyChanged"/>).</summary>
public abstract class TickedRow : INotifyPropertyChanged
{
    private bool _ticked;

    /// <summary>Ticked: "Add (n)" below the card adds it.</summary>
    public bool Ticked
    {
        get => _ticked;
        set
        {
            if (_ticked != value)
            {
                _ticked = value;
                Changed(nameof(Ticked));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>One name waiting for a decision (an unknown name from the analysis or an imgflip template).</summary>
public sealed class NameRow : TickedRow
{
    public required string Original { get; init; }

    /// <summary>Spelling the user approves (editable).</summary>
    public required string Name { get; set; }

    /// <summary>The kind chosen in the row's box, in the order of <see cref="NameKind"/>.</summary>
    public int KindIndex { get; set; }

    public bool KindEditable { get; init; } = true;

    public string FilesText { get; init; } = "";

    public bool FromImgflip { get; init; }

    /// <summary>The kinds of names with what each means (the row's box).</summary>
    public IReadOnlyList<TermKind> Kinds { get; init; } = [];

    public string TickName => L10n.Format(Strings.Terms_GapTickName, Original);

    public override string ToString() => Original; // UI Automation name
}

/// <summary>
/// A word of the descriptions that is no term (<see cref="TermGaps"/>), with its line, the box to tick, its kind and - for
/// content - its group (only a folder of the term list; the group for own terms unless another is chosen), and the names
/// of its boxes and button for screen readers (built with the list). A class with reference equality, like
/// <see cref="TermListRow"/>.
/// </summary>
public sealed class TermGapRow : TickedRow
{
    private TermKind _kind;
    private string _group;

    public TermGapRow(string word, string note, IReadOnlyList<TermKind> kinds, IReadOnlyList<string> groups, string group)
    {
        Word = word;
        Note = note;
        Kinds = kinds;
        Groups = groups;
        _kind = kinds[0];
        _group = group;
        TickName = L10n.Format(Strings.Terms_GapTickName, word);
        KindName = L10n.Format(Strings.Terms_GapKindName, word);
        GroupName = L10n.Format(Strings.Terms_GapGroupName, word);
        HideName = L10n.Format(Strings.Terms_GapHideName, word);
    }

    public string Word { get; }

    public string Note { get; }

    public IReadOnlyList<TermKind> Kinds { get; }

    /// <summary>The groups of content terms to choose from.</summary>
    public IReadOnlyList<string> Groups { get; }

    /// <summary>The kind chosen in the row's box.</summary>
    public TermKind Kind
    {
        get => _kind;
        set
        {
            if (value is not null && value != _kind)
            {
                _kind = value;
                Changed(nameof(Kind));
                Changed(nameof(GroupEnabled));
                Changed(nameof(GroupChoices));
                Changed(nameof(ShownGroup));
            }
        }
    }

    /// <summary>The group chosen for content (kept while another kind is chosen).</summary>
    public string Group
    {
        get => _group;
        set
        {
            if (value is not null && value != _group)
            {
                _group = value;
                Changed(nameof(Group));
                Changed(nameof(ShownGroup));
            }
        }
    }

    /// <summary>Only content goes into a group.</summary>
    public bool GroupEnabled => _kind.IsContent;

    /// <summary>What the group box offers: the groups for content, "no group" for any other kind.</summary>
    public IReadOnlyList<string> GroupChoices => _kind.IsContent ? Groups : [Strings.Terms_NoGroup];

    /// <summary>What the group box shows.</summary>
    public string ShownGroup
    {
        get => _kind.IsContent ? _group : Strings.Terms_NoGroup;
        set
        {
            if (_kind.IsContent && value is not null)
            {
                Group = value;
            }
        }
    }

    /// <summary>Where the word goes: its group for content, else the list of its kind.</summary>
    public TermPlace Place => _kind.IsContent ? new TermPlace(CandidateKind.Content, _group) : _kind.Place;

    public string TickName { get; }

    public string KindName { get; }

    public string GroupName { get; }

    public string HideName { get; }

    public override string ToString() => Word + ", " + Note;
}

/// <summary>
/// The page of suggestions ("approvals" inside the app): what could come into the term list - own tags and words of the
/// descriptions that are no term (<see cref="TermGaps"/>), unknown names the models proposed, the imgflip template list.
/// In each card the rows are ticked and one "Add (n)" adds them; what is ticked and chosen stays while the page loads
/// again (after an add, a "Don't suggest" or coming back). The ticked words are added in one change with one question
/// (<see cref="TermAdding"/>); approving names writes vocabulary.json (<see cref="VocabularyFile"/>) and queues the files
/// where a model named them (<see cref="VocabularyChanges"/>); they are analysed again by the next run. Nothing changes
/// while terms are missing from the file (decided on the overview first).
/// </summary>
public partial class ApprovalsPage : UserControl, IPage
{
    private readonly AppSession _session;
    private IReadOnlyList<string>? _imgflip; // fetched in this session (only on request)
    private bool _busy;
    private readonly Action<string> _navigate;
    private Vocabulary? _file; // the file as written: the words left out of the suggestions
    private bool _held;        // terms missing from the file: changes wait
    private bool _showGaps;
    // what was ticked and chosen in the rows, kept while the page loads again (words and names by their spelling)
    private readonly Dictionary<string, (bool Ticked, string Kind, string Group)> _gapState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (bool Ticked, int Kind, string Name)> _nameState = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="navigate">Opens another page (links to the term list, the setup and the overview).</param>
    public ApprovalsPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        TextLink.Show(TermsNote, Strings.Approvals_TermsNote, Strings.Common_ToTerms, "terms", _navigate, "ApprovalsTermsLink");
    }

    public async void OnShown() => await LoadAsync();

    /// <summary>An action is being asked about or saved.</summary>
    internal bool Busy => _busy;

    /// <summary>"gaps": the links to the missing terms (overview, question before the full run) - the card of the words,
    /// once the page has loaded.</summary>
    public void ShowSection(string section)
    {
        if (section == "gaps")
        {
            _showGaps = true;
            if (!_busy && Cards.Visibility == Visibility.Visible && GapsCard.Visibility == Visibility.Visible)
            {
                GapsCard.BringIntoView();
            }
        }
    }

    private string? VocabularyPath => _session.Context is { } ctx ? ctx.VocabularyFile : null;

    private static string Paragraphs(params string[] parts) => string.Join("\n", parts.Where(p => p.Length > 0));

    private async Task LoadAsync()
    {
        if (_session.Context is not { } ctx)
        {
            // nothing to decide without the settings: only the reason
            ProblemText.Text = _session.Problem ?? Strings.Common_NoConfig;
            ProblemBox.Visibility = Visibility.Visible;
            StateBox.Visibility = Visibility.Collapsed;
            Cards.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var log = _session.Log;
            var (file, vocab, pending, gaps, held) = await Task.Run(() =>
            {
                var pipe = ctx.CreatePipeline();
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var s = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log); // the file as it is now counts
                var vocab = ctx.LoadVocabulary(); // without blocked terms and switched-off areas
                // own tags and words of the descriptions that are no term
                var gaps = TermGaps.For(c, RunController.InSelection(c, ctx.Config), ctx.DescriptionVersion, pipe.Vocabulary);
                return (ctx.LoadVocabularyFile(), vocab, Approvals.Pending(c, vocab), gaps, s.Held);
            });
            _file = file;
            _held = held;
            ShowGaps(gaps, file);
            ShowState(gaps.Count, pending.Count, held);
            KeepNames(PendingList);
            PendingList.ItemsSource = Watch(pending.Select(p => Kept(new NameRow
            {
                Original = p.Name,
                Name = p.Name,
                KindIndex = (int)p.Kind,
                Kinds = TermKinds.Names(file),
                // a name that is no valid tag says so before "Add" refuses it
                FilesText = L10n.Plural(p.Files, Strings.Approvals_NamedIn_One, Strings.Approvals_NamedIn_Other)
                            + (Vocabulary.IsValidTag(p.Name) ? "" : " · " + L10n.Format(Strings.Approvals_NameInvalid, Vocabulary.MaxLength)),
            })).ToList());
            PendingList.Visibility = PendingFooter.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateFooters();
            var off = new[] { AnalysisArea.Franchises, AnalysisArea.Celebrities, AnalysisArea.Templates }.Where(a => !vocab.IsAreaEnabled(a)).ToList();
            TextLink.Show(PendingInfo, Paragraphs(
                pending.Count == 0 ? Strings.Approvals_NoPending : Strings.Approvals_Pending, // the count is in the line above
                pending.Count == 0 ? "" : Strings.Approvals_NamesHow,
                off.Count > 0 ? L10n.Format(Strings.Approvals_SwitchedOff, string.Join(", ", off.Select(AnalysisLabels.Brief))) : ""),
                off.Count > 0 ? Strings.Common_ToSetting : null, "setup#analysis", _navigate, "SwitchedOffLink");
            ShowImgflip(vocab);
            if (held)
            {
                TextLink.Show(ProblemText, Strings.Approvals_Held, Strings.Terms_ToOverview, "overview", _navigate, "ApprovalsProblemLink");
                ProblemBox.Visibility = Visibility.Visible;
            }
            else
            {
                ProblemBox.Visibility = Visibility.Collapsed;
            }
            // missing terms are decided first: changes wait, fetching the template list and the ways to other pages stay
            GapsCard.IsEnabled = PendingList.IsEnabled = PendingFooter.IsEnabled = ImgflipList.IsEnabled = ImgflipFooter.IsEnabled = ImgflipTickAllButton.IsEnabled = !held;
            Cards.Visibility = Visibility.Visible;
            if (_showGaps && GapsCard.Visibility == Visibility.Visible)
            {
                GapsCard.BringIntoView();
            }
            _showGaps = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or ConfigException
                                       or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(e, Strings.Approvals_Unreadable));
            StateBox.Visibility = Visibility.Collapsed;
            Cards.Visibility = Visibility.Collapsed;
            _session.Log.Error("Approvals", "Approvals not readable", e);
        }
    }

    /// <summary>
    /// The line under the subtitle: how many words and names wait, or that nothing does. Left out while terms are missing
    /// from the file (the problem box says what to do first).
    /// </summary>
    private void ShowState(int words, int names, bool held)
    {
        var parts = new List<string>();
        if (words > 0)
        {
            parts.Add(L10n.Plural(words, Strings.Approvals_StateWords_One, Strings.Approvals_StateWords_Other));
        }
        if (names > 0)
        {
            parts.Add(L10n.Plural(names, Strings.Approvals_StateNames_One, Strings.Approvals_StateNames_Other));
        }
        StateText.Text = parts.Count switch
        {
            0 => Strings.Approvals_State_None,
            1 => L10n.Format(words + names == 1 ? Strings.Approvals_StateWaits_One : Strings.Approvals_StateWaits_Other, parts[0]),
            _ => L10n.Format(Strings.Approvals_StateWaits_Other, L10n.Format(Strings.Approvals_StateBoth, parts[0], parts[1])),
        };
        StateBox.Visibility = held ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The line under a suggested word: where it comes from and on how many files.</summary>
    private static string GapNote(TermGap g) =>
        g.Own ? L10n.Plural(g.Files, Strings.Terms_GapOwn_One, Strings.Terms_GapOwn_Other)
        : g.WithoutTags == 0 ? L10n.Plural(g.Files, Strings.Terms_GapIn_One, Strings.Terms_GapIn_Other)
        : L10n.Format(g.Files == 1 ? Strings.Terms_GapFiles_One : Strings.Terms_GapFiles_Other, g.Files, g.WithoutTags);

    /// <summary>
    /// The card of the words: shown while there is a word to suggest or a word left out; without a word a line says so.
    /// Each row offers the kinds (content first) and the groups of content terms, the group for own terms chosen; what was
    /// ticked and chosen before stays.
    /// </summary>
    private void ShowGaps(IReadOnlyList<TermGap> gaps, Vocabulary file)
    {
        foreach (var row in GapList.ItemsSource as IEnumerable<TermGapRow> ?? [])
        {
            _gapState[row.Word] = (row.Ticked, row.Kind.Name, row.Group);
        }
        var hidden = file.NotSuggested;
        var kinds = TermKinds.All(file);
        var own = TermKinds.OwnGroup(file);
        List<string> groups = [.. TermListPage.Groups(file).Select(g => g.Label)];
        if (!groups.Contains(own, StringComparer.Ordinal))
        {
            groups.Insert(0, own); // created with the first word added to it
        }
        GapsCard.Visibility = gaps.Count > 0 || hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GapList.ItemsSource = Watch(gaps.Select(g =>
        {
            var row = new TermGapRow(g.Word, GapNote(g), kinds, groups, own);
            if (_gapState.TryGetValue(g.Word, out var kept))
            {
                row.Kind = kinds.FirstOrDefault(k => k.Name == kept.Kind) ?? row.Kind;
                row.Group = groups.Contains(kept.Group, StringComparer.Ordinal) ? kept.Group : row.Group;
                row.Ticked = kept.Ticked;
            }
            return row;
        }).ToList());
        GapList.Visibility = GapsFooter.Visibility = gaps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GapsNone.Visibility = gaps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        GapsHidden.Text = hidden.Count > 0 ? L10n.Format(Strings.Terms_GapsHidden, string.Join(", ", hidden)) : "";
        GapsHiddenRow.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFooters();
    }

    /// <summary>Keeps what is ticked and chosen in the rows of <paramref name="list"/> for the next time it is built.</summary>
    private void KeepNames(ItemsControl list)
    {
        foreach (var row in list.ItemsSource as IEnumerable<NameRow> ?? [])
        {
            _nameState[row.Original] = (row.Ticked, row.KindIndex, row.Name);
        }
    }

    /// <summary>A name row as it was before the page loaded again.</summary>
    private NameRow Kept(NameRow row)
    {
        if (_nameState.TryGetValue(row.Original, out var kept))
        {
            row.Ticked = kept.Ticked;
            row.Name = kept.Name;
            if (row.KindEditable)
            {
                row.KindIndex = kept.Kind;
            }
        }
        return row;
    }

    /// <summary>Follows the boxes of <paramref name="rows"/>: the lines and buttons below the cards count what is ticked.</summary>
    private List<T> Watch<T>(List<T> rows) where T : TickedRow
    {
        foreach (var row in rows)
        {
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TickedRow.Ticked))
                {
                    UpdateFooters();
                }
            };
        }
        return rows;
    }

    private static List<T> TickedIn<T>(ItemsControl list) => [.. (list.ItemsSource as IEnumerable<T> ?? []).Where(r => r is TickedRow { Ticked: true })];

    /// <summary>The line and the button below each card: how many are ticked, "Add (n)" only with any.</summary>
    private void UpdateFooters()
    {
        var words = TickedIn<TermGapRow>(GapList).Count;
        GapsTicked.Text = words == 0 ? Strings.Terms_NoneTicked : L10n.Format(Strings.Terms_GapsTicked, words);
        Footer(GapsAddButton, words);
        var names = TickedIn<NameRow>(PendingList).Count;
        PendingTicked.Text = names == 0 ? Strings.Terms_NoneTicked : L10n.Format(Strings.Approvals_Ticked, names);
        Footer(PendingAddButton, names);
        var templates = TickedIn<NameRow>(ImgflipList).Count;
        ImgflipTicked.Text = templates == 0 ? Strings.Terms_NoneTicked : L10n.Format(Strings.Approvals_Ticked, templates);
        Footer(ImgflipAddButton, templates);
    }

    private static void Footer(Button add, int ticked)
    {
        add.Content = L10n.Format(Strings.Terms_AddTicked, ticked);
        add.IsEnabled = ticked > 0;
    }

    private async void GapsAdd_Click(object sender, RoutedEventArgs e) => await AddWordsAsync();

    /// <summary>
    /// "Add (n)" below the words: the ticked words go in one change of the file with one question
    /// (<see cref="TermAdding"/>) - each with its kind and, for content, its group; they then leave the card.
    /// </summary>
    internal async Task AddWordsAsync()
    {
        var ticked = TickedIn<TermGapRow>(GapList);
        if (_busy || _held || _session.Context is null || ticked.Count == 0)
        {
            return;
        }
        _busy = true;
        try
        {
            var outcome = await TermAdding.AddAsync(_session, Window.GetWindow(this), [.. ticked.Select(r => (r.Word, r.Place))]);
            if (outcome is null)
            {
                StatusBox.Visibility = Visibility.Collapsed; // cancelled: nothing to report
                return;
            }
            if (outcome.Refused is { } line)
            {
                ShowLine(line);
                return;
            }
            foreach (var row in ticked)
            {
                _gapState.Remove(row.Word);
            }
            await LoadAsync();
            Show(Paragraphs(Added(ticked.Select(r => r.Word.Trim()).ToList()), TermAdding.Requeued(outcome.Added)));
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Names listed in a line of what was added; more are counted.</summary>
    private const int AddedNames = 5;

    /// <summary>What was added: one word by name, several with their number and names (the first few, then how many more).</summary>
    private static string Added(List<string> names) => names.Count == 1
        ? L10n.Format(Strings.Terms_Added, names[0])
        : L10n.Format(Strings.Terms_AddedMany, L10n.Plural(names.Count, Strings.Terms_TermCount_One, Strings.Terms_TermCount_Other),
            names.Count <= AddedNames ? string.Join(", ", names)
                : string.Join(", ", names.Take(AddedNames)) + " " + L10n.Plural(names.Count - AddedNames, Strings.Terms_MoreWords_One, Strings.Terms_MoreWords_Other));

    /// <summary>"Nicht vorschlagen": the word is kept in the term list ("notSuggested") and left out on every PC.</summary>
    private async void GapHide_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermGapRow row && _session.Context is { } ctx)
        {
            await ChangeNotSuggestedAsync(() => VocabularyFile.SetNotSuggested(ctx.VocabularyFile, row.Word, true));
        }
    }

    /// <summary>"Alle wieder vorschlagen": the words left out come back.</summary>
    private async void GapsShowAgain_Click(object sender, RoutedEventArgs e)
    {
        if (_file is { } file && _session.Context is { } ctx)
        {
            var words = file.NotSuggested.ToList();
            await ChangeNotSuggestedAsync(() =>
            {
                foreach (var w in words)
                {
                    VocabularyFile.SetNotSuggested(ctx.VocabularyFile, w, false);
                }
            });
        }
    }

    private async Task ChangeNotSuggestedAsync(Action change)
    {
        if (_busy || _held)
        {
            return;
        }
        _busy = true;
        try
        {
            await Task.Run(change);
            _session.Log.Info("Terms", "Words left out of the missing terms changed");
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Terms", "Words left out of the missing terms not saved: " + ex.Message);
            return;
        }
        finally
        {
            _busy = false;
        }
        await LoadAsync();
    }

    /// <summary>For the test bench: the imgflip list as if it had just been fetched (the real fetch needs the internet).</summary>
    internal void ShowTemplates(IReadOnlyList<string> names)
    {
        _imgflip = names;
        ShowImgflip(_session.Context!.LoadVocabulary());
    }

    private void ShowImgflip(Vocabulary vocab)
    {
        if (_imgflip is null || !vocab.IsAreaEnabled(AnalysisArea.Templates))
        {
            TextLink.Show(ImgflipInfo, _imgflip is null ? Strings.Approvals_NotFetched : Strings.Approvals_TemplatesOff,
                _imgflip is null ? null : Strings.Common_ToSetting, "setup#analysis", _navigate, "TemplatesOffLink");
            ImgflipList.ItemsSource = null;
            ImgflipList.Visibility = ImgflipFooter.Visibility = Visibility.Collapsed;
            ImgflipTickAllButton.Visibility = Visibility.Collapsed;
            UpdateFooters();
            return;
        }
        var fresh = Approvals.NewTemplates(_imgflip, vocab);
        KeepNames(ImgflipList);
        ImgflipList.ItemsSource = Watch(fresh.Select(n => Kept(new NameRow
        {
            Original = n, Name = n, KindIndex = (int)NameKind.Template, KindEditable = false, FromImgflip = true, Kinds = TermKinds.Names(vocab),
        })).ToList());
        ImgflipList.Visibility = ImgflipFooter.Visibility = fresh.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFooters();
        ImgflipInfo.Text = fresh.Count == 0
            ? L10n.Format(Strings.Approvals_FetchedAllDecided, _imgflip.Count)
            : L10n.Format(Strings.Approvals_Fetched, _imgflip.Count, fresh.Count);
        ImgflipTickAllButton.Visibility = fresh.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Show(string text) => ShowLine("✓ " + text);

    /// <summary>
    /// A line as it is (an error line from <see cref="ErrorText"/> brings its own "✗"): in a success box, an error in a
    /// critical box; scrolled into view, since the button that was clicked may be far down the page.
    /// </summary>
    private void ShowLine(string line)
    {
        Status.Text = line;
        StatusBox.Style = (Style)FindResource(line.StartsWith('✗') ? "CriticalBox" : "SuccessBox");
        StatusBox.Visibility = Visibility.Visible;
        StatusBox.BringIntoView();
    }

    /// <summary>
    /// Keeps runs away while the term list changes (a run would go on with the old one); null while one runs or something
    /// else holds them - the page then says why. Dispose when done.
    /// </summary>
    private IDisposable? Reserve()
    {
        var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary)));
        if (reservation is null)
        {
            ShowLine(_session.Runs.BusyText);
        }
        return reservation;
    }

    /// <summary>Queues the files the change affects (normally done by the next run) to show how many.</summary>
    private async Task<(int Added, int Total)> QueueAsync()
    {
        var pipe = _session.Context!.CreatePipeline(); // strictness + areas in effect
        return await Task.Run(() =>
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            var before = c.PendingReanalysis();
            var total = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, _session.Log).Queued;
            return (Math.Max(0, total - before), total);
        });
    }

    private static string Requeued((int Added, int Total) q) => (q.Added switch
    {
        0 => Strings.Approvals_RequeuedNone,
        _ => L10n.Plural(q.Added, Strings.Approvals_Requeued_One, Strings.Approvals_Requeued_Other),
    }) + (q.Total > q.Added ? " " + L10n.Format(Strings.Approvals_QueuedTotal, L10n.Plural(q.Total, Strings.Common_Files_One, Strings.Common_Files_Other)) : "");

    private static string Kind(NameKind k) => k switch
    {
        NameKind.Franchise => Strings.Terms_KindFranchise,
        NameKind.Celebrity => Strings.Terms_KindCelebrity,
        _ => Strings.Terms_KindTemplate,
    };

    private async void PendingAdd_Click(object sender, RoutedEventArgs e) => await ApproveAsync(TickedIn<NameRow>(PendingList));

    private async void ImgflipAdd_Click(object sender, RoutedEventArgs e) => await ApproveAsync(TickedIn<NameRow>(ImgflipList));

    /// <summary>"Tick all" of the imgflip list: every template that is not decided yet.</summary>
    private void TickAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in ImgflipList.ItemsSource as IEnumerable<NameRow> ?? [])
        {
            row.Ticked = true;
        }
    }

    /// <summary>
    /// "Add (n)" below the names or templates: writes the ticked names into the term list (one change per kind) and
    /// queues the files where a model named them. An invalid edited name stops it before anything is written.
    /// </summary>
    internal async Task ApproveAsync(IReadOnlyList<NameRow> rows)
    {
        if (_busy || _held || VocabularyPath is not { } path || rows.Count == 0)
        {
            return;
        }
        using var reservation = Reserve();
        if (reservation is null)
        {
            return;
        }
        _busy = true;
        try
        {
            var kinds = rows.GroupBy(r => (NameKind)r.KindIndex).ToList();
            foreach (var name in rows.Select(r => r.Name.Trim()))
            {
                if (!Vocabulary.IsValidTag(name))
                {
                    throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_InvalidTag), name, Vocabulary.MaxLength));
                }
            }
            foreach (var kind in kinds)
            {
                VocabularyFile.Approve(path, [.. kind.Select(r => (r.Name.Trim(), r.FromImgflip ? null : (string?)r.Original))], kind.Key);
            }
            var queued = await QueueAsync();
            foreach (var row in rows)
            {
                _nameState.Remove(row.Original);
                _session.Log.Info("Approvals", $"Approved: {row.Name.Trim()} ({(NameKind)row.KindIndex}){(row.Name.Trim() != row.Original ? $", named as {row.Original}" : "")}" +
                                               $"{(row.FromImgflip ? ", from the imgflip list" : "")}");
            }
            Show(Paragraphs(rows.Count == 1
                ? L10n.Format(Strings.Approvals_Approved, rows[0].Name.Trim(), Kind((NameKind)rows[0].KindIndex))
                : Added(rows.Select(r => r.Name.Trim()).ToList()), Requeued(queued)));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Approvals", $"Approving {string.Join(", ", rows.Select(r => r.Name))} failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async void Decline_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _held || VocabularyPath is not { } path || (sender as FrameworkElement)?.DataContext is not NameRow row)
        {
            return;
        }
        using var reservation = Reserve();
        if (reservation is null)
        {
            return;
        }
        _busy = true;
        try
        {
            VocabularyFile.Decline(path, row.Original);
            _session.Log.Info("Approvals", $"Declined: {row.Original}{(row.FromImgflip ? " (imgflip list)" : "")}");
            Show(L10n.Format(Strings.Approvals_Declined, row.Original));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Approvals", $"Declining {row.Original} failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async void Imgflip_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || VocabularyPath is not { } path)
        {
            return;
        }
        _busy = true;
        ImgflipButton.IsEnabled = false;
        ImgflipInfo.Text = Strings.Approvals_Fetching;
        try
        {
            _imgflip = await Task.Run(() => ImgflipTemplates.FetchAsync());
            _session.Log.Info("Approvals", $"imgflip template list fetched: {_imgflip.Count} names");
            ShowImgflip(_session.Context!.LoadVocabulary());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException
                                       or ConfigException or IOException)
        {
            ImgflipInfo.Text = Strings.Approvals_FetchFailed;
            _session.Log.Warn("Approvals", "imgflip template list not available: " + ex.Message);
        }
        finally
        {
            ImgflipButton.IsEnabled = true;
            _busy = false;
        }
    }
}

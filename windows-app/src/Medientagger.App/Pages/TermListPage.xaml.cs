using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>An entry of the left column before it becomes a row (<see cref="TermGroupRow"/>): its name and its place.</summary>
public sealed record TermListChoice(string Label, TermPlace Place);

/// <summary>
/// A group of the left column: its name, its number of terms and whether it is the one shown (marked however the group
/// was chosen). A class with reference equality, like <see cref="TermListRow"/>; the name is what a screen reader reads
/// for it.
/// </summary>
public sealed class TermGroupRow(string label, TermPlace place, int count, bool selected, string group, bool own = false) : INotifyPropertyChanged
{
    private bool _selected = selected;

    public string Label { get; } = label;

    public TermPlace Place { get; } = place;

    public string Count { get; } = count.ToString("N0", CultureInfo.CurrentCulture);

    /// <summary>"own" beside a group the shipped term list does not have, else empty.</summary>
    public string OwnMark { get; } = own ? Strings.Terms_OwnMark : "";

    /// <summary>The group shown at the right: its choice is marked.</summary>
    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected != value)
            {
                _selected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
    }

    /// <summary>The radio group of the page the row belongs to.</summary>
    public string Group { get; } = group;

    public string Name { get; } = label + (own ? ", " + Strings.Terms_OwnMark : "") + ", " + L10n.Plural(count, Strings.Terms_TermCount_One, Strings.Terms_TermCount_Other);

    public event PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => Name;
}

/// <summary>
/// A term as the page lists it: the term and a line about it (files with it as an AI tag, blocked, its group). A class
/// with reference equality, not a record: UI Automation keeps the peers of list items by equality, so the equal rows of
/// a list shown again would keep the peers of the old rows, without the rows' buttons.
/// </summary>
public sealed class TermListRow(string term, string note, bool blocked = false, bool removable = true)
{
    public string Term { get; } = term;

    public string Note { get; } = note;

    /// <summary>Never given as a tag; the row's button allows it again.</summary>
    public bool Blocked { get; } = blocked;

    /// <summary>The row has "Remove" (not for the image types the app sets).</summary>
    public bool Removable { get; } = removable;

    /// <summary>What UI Automation names the row (a screen reader reads it).</summary>
    public override string ToString() => Term + ", " + Note;
}

/// <summary>
/// The term list of the tag language in the app ("All functions"): add a term to a group or kind, move one to another
/// group or kind, remove one, allow a blocked one again; add, rename and delete groups. The groups of content terms are
/// only folders of the list - moving a term between them or renaming one changes no tag and no analysis. Before adding
/// (or changing a kind) the page counts the files the change would analyse again and asks if there are any - a change of
/// kind always asks; before removing a term that is an AI tag somewhere, it asks with the number of files and of those in
/// Nextcloud. Removing here is the consent the overview otherwise asks for. All of it is refused while a run is active,
/// and while terms are missing from the file (that is decided on the overview first). The image types are listed too,
/// but the app sets them: they are only allowed again. Renaming a term and other words for it stay in the file.
/// </summary>
public partial class TermListPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly string _radioGroup = "terms-" + Guid.NewGuid().ToString("N");
    private Vocabulary? _file;
    private List<TermListChoice>? _choices;
    private TermPlace? _shown;
    private IReadOnlyDictionary<string, (int Files, int OnServer)> _use = new Dictionary<string, (int, int)>();
    private HashSet<string> _ownGroups = [];
    private bool _held;
    private bool _busy;

    public TermListPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        _searchDelay.Tick += (_, _) => ShowRows();
        GroupsHeading.Text = Strings.Terms_Groups.ToUpper(CultureInfo.CurrentUICulture);
        KindsHeading.Text = Strings.Terms_OtherKinds.ToUpper(CultureInfo.CurrentUICulture);
    }

    /// <summary>The list of the image types: shown and allowed again, never added to or removed from.</summary>
    private static readonly TermPlace Types = new(CandidateKind.Type);

    public async void OnShown() => await LoadAsync();

    /// <summary>An add or remove is being asked about or saved.</summary>
    internal bool Busy => _busy;

    /// <summary>The group whose terms are shown (without a search text).</summary>
    internal TermPlace? Shown => _shown;

    /// <summary>The groups of content terms (file order; not the greetings, which are a kind of their own).</summary>
    internal static List<TermListChoice> Groups(Vocabulary v) =>
        [.. v.Categories.Keys.Where(g => g != v.GreetingsGroup).Select(g => new TermListChoice(g, new TermPlace(CandidateKind.Content, g)))];

    /// <summary>The other kinds of the left column: greetings in the image, meme topics, the three kinds of names, the image types.</summary>
    internal static List<TermListChoice> Kinds(Vocabulary v)
    {
        var kinds = new List<TermListChoice>();
        if (v.GreetingsGroup is { } greetings && v.Categories.ContainsKey(greetings))
        {
            kinds.Add(new(Strings.Terms_GroupGreetings, new TermPlace(CandidateKind.Content, greetings)));
        }
        kinds.AddRange([
            new(Strings.Terms_GroupTopics, new TermPlace(CandidateKind.Topic)),
            new(Strings.Terms_GroupFranchises, new TermPlace(CandidateKind.Franchise)),
            new(Strings.Terms_GroupCelebrities, new TermPlace(CandidateKind.Celebrity)),
            new(Strings.Terms_GroupTemplates, new TermPlace(CandidateKind.Template)),
            new(Strings.Terms_GroupTypes, Types),
        ]);
        return kinds;
    }

    /// <summary>A group of content terms of the user's list (not the greetings): it can be renamed and deleted.</summary>
    private bool IsGroup(TermPlace place) => place.Kind == CandidateKind.Content && place.Group is not null && place.Group != _file?.GreetingsGroup;

    private static IReadOnlyList<string> TermsOf(Vocabulary v, TermPlace place) => place.Kind switch
    {
        CandidateKind.Content => v.Categories.GetValueOrDefault(place.Group!) ?? [],
        CandidateKind.Topic => v.MemeTopics,
        CandidateKind.Franchise => v.Franchises,
        CandidateKind.Celebrity => v.Celebrities,
        CandidateKind.Type => [.. v.ImageTypes.Where(t => t != v.PhotoType)], // the photo type is never a tag
        _ => v.MemeTemplates,
    };

    /// <summary>The area of the setup card "Analysis" that switches these terms off, or null.</summary>
    private static AnalysisArea? AreaOf(Vocabulary v, TermPlace place) => place.Kind switch
    {
        CandidateKind.Type => AnalysisArea.ImageTypeTags,
        CandidateKind.Topic => AnalysisArea.Topics,
        CandidateKind.Franchise => AnalysisArea.Franchises,
        CandidateKind.Celebrity => AnalysisArea.Celebrities,
        CandidateKind.Template => AnalysisArea.Templates,
        _ when place.Group is not null && place.Group == v.GreetingsGroup => AnalysisArea.Greetings,
        _ => null,
    };

    internal async Task LoadAsync()
    {
        if (_session.Context is not { } ctx)
        {
            ShowProblem(_session.Problem ?? Strings.Common_NoConfig, null, null);
            Cards.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var log = _session.Log;
            var (file, use, held, shipped) = await Task.Run(() =>
            {
                var pipe = ctx.CreatePipeline();
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var s = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log); // the file as it is now counts
                var f = ctx.LoadVocabularyFile();
                return (f, c.TermUse(), s.Held, ShippedGroups(ctx, f.Language));
            });
            _file = file;
            _use = use;
            _held = held;
            Subtitle.Text = L10n.Format(Strings.Terms_Subtitle, ModelPrompts.For(ctx.Config.Analysis.TagLanguage).Name); // as the setup names it
            var groups = Groups(file);
            // a group the shipped list does not have is the user's own (none is marked when that list is not readable)
            _ownGroups = shipped is null ? [] : groups.Select(g => g.Label).Where(g => !shipped.Contains(g)).ToHashSet(StringComparer.Ordinal);
            _choices = [.. groups, .. Kinds(file)];
            _shown = _choices.FirstOrDefault(c => c.Place == _shown)?.Place ?? _choices[0].Place;
            var terms = L10n.Plural(_choices.Where(c => c.Place != Types).Sum(c => TermsOf(file, c.Place).Count), Strings.Terms_TermCount_One, Strings.Terms_TermCount_Other);
            var groupCount = L10n.Plural(groups.Count, Strings.Terms_GroupCount_One, Strings.Terms_GroupCount_Other);
            if (_ownGroups.Count > 0)
            {
                groupCount = L10n.Format(Strings.Terms_GroupCountOwn, groupCount, _ownGroups.Count);
            }
            ListInfo.Text = file.BlockedTerms.Count == 0
                ? L10n.Format(Strings.Terms_ListInfo, terms, groupCount)
                : L10n.Format(Strings.Terms_ListInfoBlocked, terms, groupCount, file.BlockedTerms.Count);
            // without descriptions a new term still finds its files through the proposals of its group
            GroupsHint.Text = ctx.DescriptionVersion is null ? Strings.Terms_GroupsHint + "\n" + Strings.Terms_GroupsHintNoDescriptions : Strings.Terms_GroupsHint;
            TextLink.Show(ApprovalsNote, Strings.Terms_ApprovalsNote, Strings.Terms_ToApprovals, "approvals", _navigate, "TermApprovalsLink");
            ShowGroups();
            ShowRows();
            if (held)
            {
                ShowProblem(Strings.Terms_Held, Strings.Terms_ToOverview, "overview");
            }
            else
            {
                ProblemBox.Visibility = Visibility.Collapsed;
            }
            // missing terms are decided first: changes wait, the search, the groups and the ways to other pages stay
            NewTerm.IsEnabled = AddButton.IsEnabled = TermList.IsEnabled = NewGroupButton.IsEnabled = RenameGroupButton.IsEnabled = RemoveGroupButton.IsEnabled = !held;
            Cards.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or ConfigException
                                       or System.Text.Json.JsonException)
        {
            ShowProblem(ErrorText.Line(e, Strings.Run_VocabularyUnreadable), null, null);
            Cards.Visibility = Visibility.Collapsed;
            _session.Log.Error("Terms", "Term list not readable", e);
        }
    }

    private void ShowProblem(string text, string? link, string? target)
    {
        TextLink.Show(ProblemText, text, link, target, _navigate, "TermsProblemLink");
        ProblemBox.Visibility = Visibility.Visible;
    }

    /// <summary>The groups of the term list shipped with the app for <paramref name="language"/>, or null when it is not readable.</summary>
    private static HashSet<string>? ShippedGroups(AppContextInfo ctx, string language)
    {
        try
        {
            var path = Path.Combine(ctx.Locations.AppDir, AppLocations.DefaultsFolder, Vocabulary.FileName(language));
            return File.Exists(path) ? Vocabulary.Load(path).Categories.Keys.ToHashSet(StringComparer.Ordinal) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ConfigException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private bool IsBlocked(string term) => _file is { } f && f.BlockedTerms.Contains(term, StringComparer.Ordinal);

    /// <summary>The line under a term: files with it as an AI tag (and of those in Nextcloud), or that it is blocked.</summary>
    private string Note(string term)
    {
        if (IsBlocked(term))
        {
            return Strings.Terms_Blocked;
        }
        var (files, onServer) = _use.GetValueOrDefault(term);
        if (files == 0)
        {
            return Strings.Terms_NoFiles;
        }
        var on = L10n.Plural(files, Strings.Terms_OnFiles_One, Strings.Terms_OnFiles_Other);
        return onServer > 0 ? L10n.Format(Strings.Terms_InNextcloud, on, onServer) : on;
    }

    /// <summary>The groups of the left column with their number of terms, the shown one chosen.</summary>
    private void ShowGroups()
    {
        if (_file is not { } v || _choices is not { } choices)
        {
            return;
        }
        TermGroupRow Row(TermListChoice c) => new(c.Label, c.Place, TermsOf(v, c.Place).Count, c.Place == _shown, _radioGroup,
            own: IsGroup(c.Place!) && _ownGroups.Contains(c.Place!.Group!));
        GroupList.ItemsSource = choices.Where(c => IsGroup(c.Place!)).Select(Row).ToList();
        KindList.ItemsSource = choices.Where(c => !IsGroup(c.Place!)).Select(Row).ToList();
    }

    /// <summary>The chosen group, or with a search text the terms of every group that contain it (with their group).</summary>
    internal void ShowRows()
    {
        _searchDelay.Stop();
        if (_file is not { } v || _choices is not { } choices || _shown is not { } shown)
        {
            return;
        }
        var label = choices.First(c => c.Place == shown).Label;
        var kind = TermKinds.Kind(shown, v);
        KindLine.Text = L10n.Format(Strings.Terms_KindLine, kind.Name, kind.Text);
        AddLabel.Text = L10n.Format(Strings.Terms_NewIn, label);
        AutomationProperties.SetName(NewTerm, AddLabel.Text);
        AddPanel.Visibility = shown == Types ? Visibility.Collapsed : Visibility.Visible;
        TermListRow Row(string term, TermPlace place, string note) => new(term, note, IsBlocked(term), removable: place != Types);
        var search = SearchBox.Text.Trim();
        List<TermListRow> rows;
        string? note = null;
        string? link = null;
        if (search.Length > 0)
        {
            rows = [.. choices.SelectMany(c => TermsOf(v, c.Place!)
                    .Where(t => t.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                    .Select(t => Row(t, c.Place!, c.Label + " – " + Note(t))))
                .OrderBy(r => r.Term, StringComparer.CurrentCulture)];
            GroupTitle.Text = Strings.Terms_AllGroups;
            KindLine.Visibility = Visibility.Collapsed;
            RenameGroupButton.Visibility = RemoveGroupButton.Visibility = Visibility.Collapsed;
            if (rows.Count == 0)
            {
                note = L10n.Format(Strings.Terms_NoneFound, search);
            }
        }
        else
        {
            rows = [.. TermsOf(v, shown).Order(StringComparer.CurrentCulture).Select(t => Row(t, shown, Note(t)))];
            GroupTitle.Text = label;
            KindLine.Visibility = Visibility.Visible;
            RenameGroupButton.Visibility = RemoveGroupButton.Visibility = IsGroup(shown) ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(RenameGroupButton, L10n.Format(Strings.Terms_RenameGroupFor, label));
            AutomationProperties.SetName(RemoveGroupButton, L10n.Format(Strings.Terms_RemoveGroupFor, label));
            if (AreaOf(v, shown) is { } area && _session.Context?.Config.Analysis.DisabledAreas.Contains(area) == true)
            {
                note = Strings.Terms_AreaOff;
                link = Strings.Common_ToSetting;
            }
            else if (shown == Types)
            {
                note = Strings.Terms_TypesNote; // why there is no field and no "Remove"
            }
            else if (rows.Count == 0)
            {
                note = Strings.Terms_Empty;
            }
        }
        GroupCount.Text = L10n.Plural(rows.Count, Strings.Terms_TermCount_One, Strings.Terms_TermCount_Other);
        TermList.ItemsSource = rows;
        TermList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (note is null)
        {
            ListNote.Visibility = Visibility.Collapsed;
        }
        else
        {
            TextLink.Show(ListNote, note, link, link is null ? null : "setup#analysis", _navigate, "TermAreaLink");
            ListNote.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Shows the terms of <paramref name="place"/> and marks its choice at the left: a chosen group shows that group, not
    /// the search.
    /// </summary>
    internal void ShowGroup(TermPlace place)
    {
        _shown = place;
        foreach (var row in new[] { GroupList, KindList }.SelectMany(list => list.ItemsSource as IEnumerable<TermGroupRow> ?? []))
        {
            row.Selected = row.Place == place;
        }
        SearchBox.Text = "";
        ShowRows();
    }

    /// <summary>A group was chosen (click, keyboard or UI Automation).</summary>
    private void Group_Checked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermGroupRow row && row.Place != _shown)
        {
            ShowGroup(row.Place);
        }
    }

    /// <summary>A click on the group already chosen leaves the search and shows the group again.</summary>
    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermGroupRow row)
        {
            ShowGroup(row.Place);
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private async void NewTerm_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await AddFromFormAsync();
        }
    }

    private async void Add_Click(object sender, RoutedEventArgs e) => await AddFromFormAsync();

    private Task AddFromFormAsync() =>
        _shown is { } place && place != Types ? AddAsync(NewTerm.Text, place, fromField: true) : Task.CompletedTask;

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermListRow row)
        {
            await RemoveAsync(row.Term);
        }
    }

    private async void Unblock_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermListRow { Blocked: true } row)
        {
            await UnblockAsync(row.Term);
        }
    }

    /// <summary>
    /// "Allow again" in the row of a blocked term (blocked in the solution assistant): takes it out of "blockedTerms"; it
    /// then counts as a new term, so the files it can be on are queued for the next run.
    /// </summary>
    private async Task UnblockAsync(string term)
    {
        if (_busy || _session.Context is not { } ctx)
        {
            return;
        }
        if (_session.RunActive)
        {
            ShowLine(_session.Runs.BusyText); // a run, or what else holds the term list
            return;
        }
        _busy = true;
        try
        {
            int added;
            using (var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary))))
            {
                if (reservation is null)
                {
                    ShowLine(_session.Runs.BusyText);
                    return;
                }
                Medientagger.Core.VocabularyFile.Unblock(ctx.VocabularyFile, [term]);
                var log = _session.Log;
                added = await Task.Run(() =>
                {
                    var pipe = ctx.CreatePipeline();
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    var before = c.PendingReanalysis();
                    return Math.Max(0, VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log).Queued - before);
                });
            }
            _session.Log.Info("Terms", $"Allowed again: {term} - {added} files to analyse again");
            await LoadAsync();
            Show(Paragraphs(L10n.Format(Strings.Terms_Allowed, term), TermAdding.Requeued(added)));
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Terms", $"Allowing {term} again failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private void Show(string text) => ShowLine("✓ " + text);

    private void ShowLine(string line)
    {
        Status.Text = line;
        StatusBox.Style = (Style)FindResource(line.StartsWith('✗') ? "CriticalBox" : "SuccessBox");
        StatusBox.Visibility = Visibility.Visible;
        StatusBox.BringIntoView();
    }

    private static string Paragraphs(params string[] parts) => string.Join("\n", parts.Where(p => p.Length > 0));

    /// <summary>
    /// Adds <paramref name="term"/> to <paramref name="place"/> with the question of <see cref="TermAdding"/>; the page
    /// then shows that group. <paramref name="fromField"/>: typed into the field, which is emptied once the term is in.
    /// </summary>
    internal async Task AddAsync(string term, TermPlace place, bool fromField = false)
    {
        if (_busy || _session.Context is null)
        {
            return;
        }
        _busy = true;
        try
        {
            var outcome = await TermAdding.AddAsync(_session, Window.GetWindow(this), term, place);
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
            if (fromField)
            {
                NewTerm.Text = "";
            }
            await LoadAsync();
            SelectList(place);
            Show(Paragraphs(L10n.Format(Strings.Terms_Added, term.Trim()), TermAdding.Requeued(outcome.Added)));
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// Removes <paramref name="term"/> from the term list. If it is an AI tag on any file, asks first with the number of
    /// files and of those in Nextcloud. The removal is accepted at once, so nothing waits on the overview.
    /// </summary>
    internal async Task RemoveAsync(string term)
    {
        if (_busy || _session.Context is not { } ctx || _file is not { } file || Medientagger.Core.VocabularyFile.PlaceOf(file, term) is not { } place)
        {
            return;
        }
        if (_session.RunActive)
        {
            ShowLine(_session.Runs.BusyText); // a run, or what else holds the term list
            return;
        }
        _busy = true;
        try
        {
            var (files, onServer) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return c.TermUse().GetValueOrDefault(term);
            });
            var isName = place.Kind is CandidateKind.Franchise or CandidateKind.Celebrity or CandidateKind.Template;
            if (files > 0)
            {
                var on = L10n.Plural(files, Strings.Common_Files_One, Strings.Common_Files_Other);
                var question = Paragraphs(onServer > 0 ? L10n.Format(Strings.Terms_RemoveQuestion, on, onServer) : L10n.Format(Strings.Terms_RemoveQuestionLocal, on),
                    isName ? Strings.Terms_RemoveName : "");
                // taking tags off Nextcloud warns like the overview's "Remove tags"
                if (!AppDialog.Confirm(Window.GetWindow(this), onServer > 0 ? DialogTone.Warning : DialogTone.Question, L10n.Format(Strings.Terms_RemoveTitle, term),
                        question, Strings.Terms_Remove))
                {
                    StatusBox.Visibility = Visibility.Collapsed; // cancelled: nothing to report
                    return;
                }
            }
            using (var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary))))
            {
                if (reservation is null)
                {
                    ShowLine(_session.Runs.BusyText);
                    return;
                }
                Medientagger.Core.VocabularyFile.Remove(ctx.VocabularyFile, term);
                var log = _session.Log;
                await Task.Run(() =>
                {
                    var pipe = ctx.CreatePipeline();
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log, accept: [term]); // removed here = agreed to
                });
            }
            if (onServer > 0)
            {
                _session.Background.CompareSoon(); // the tag comes off the server with the next run, also in the background
            }
            _session.Log.Info("Terms", $"Removed: {term} ({TermAdding.Describe(place)}) - an AI tag on {files} files, {onServer} of them on the server");
            await LoadAsync();
            Show(Paragraphs(L10n.Format(Strings.Terms_Removed, term), onServer > 0 ? Strings.Terms_RemovedServer : "",
                isName ? Strings.Terms_RemoveName : ""));
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Terms", $"Removing {term} failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Shows the group of <paramref name="place"/>, chosen in the left column (after adding to it: the new term is in view).</summary>
    private void SelectList(TermPlace place)
    {
        if (_choices is { } choices && choices.Any(c => c.Place == place))
        {
            ShowGroup(place);
        }
    }

    /// <summary>A place "Move …" offers for a term: another group, a new group (no place: its name is asked) or another kind.</summary>
    internal sealed record MoveTarget(string Label, string? Text, TermPlace? Place, bool IsKind)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// What "Move …" offers for <paramref name="term"/>: the other groups of content terms and a new one (a term of
    /// another kind becomes content there), then the other kinds - content goes to the group for own terms.
    /// </summary>
    internal List<MoveTarget> MoveTargets(string term)
    {
        if (_file is not { } v || Medientagger.Core.VocabularyFile.PlaceOf(v, term) is not { } from)
        {
            return [];
        }
        var targets = Groups(v).Where(g => g.Place != from).Select(g => new MoveTarget(g.Label, null, g.Place, IsKind: false)).ToList();
        targets.Add(new(Strings.Terms_NewGroupMenu, null, null, IsKind: false));
        var kind = TermKinds.Kind(from, v);
        targets.AddRange(TermKinds.All(v).Where(k => k.Name != kind.Name)
            .Select(k => new MoveTarget(k.Name, k.Text, k.IsContent ? new TermPlace(CandidateKind.Content, TermKinds.OwnGroup(v)) : k.Place, IsKind: true)));
        return targets;
    }

    /// <summary>"Move …" in a row: a menu with the groups, "New group …" and "Change kind" with the kinds and what each means.</summary>
    private void Move_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: TermListRow row } button)
        {
            return;
        }
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        AutomationProperties.SetName(menu, L10n.Format(Strings.Terms_MoveFor, row.Term));
        menu.Items.Add(new MenuItem { Header = Strings.Terms_MoveToGroup, IsEnabled = false });
        var kinds = new MenuItem { Header = TwoLines(Strings.Terms_KindChange, Strings.Terms_KindChangeMenuText) };
        AutomationProperties.SetName(kinds, Strings.Terms_KindChange);
        foreach (var target in MoveTargets(row.Term))
        {
            var item = new MenuItem { Header = target.Text is null ? target.Label : TwoLines(target.Label, target.Text) };
            AutomationProperties.SetName(item, target.Label);
            item.Click += async (_, _) => await MoveFromMenuAsync(row.Term, target);
            (target.IsKind ? kinds.Items : menu.Items).Add(item);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(kinds);
        menu.IsOpen = true;
    }

    /// <summary>A menu entry of two lines: the name and, smaller, what it means.</summary>
    private static StackPanel TwoLines(string name, string text)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = name });
        panel.Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.FindResource("Caption") });
        return panel;
    }

    private async Task MoveFromMenuAsync(string term, MoveTarget target)
    {
        var to = target.Place;
        if (to is null)
        {
            var name = AppDialog.AskText(Window.GetWindow(this), Strings.Terms_NewGroupTitle, L10n.Format(Strings.Terms_NewGroupForText, term),
                Strings.Terms_GroupName, "", Strings.Terms_NewGroupMove);
            if (name is null)
            {
                return;
            }
            to = new TermPlace(CandidateKind.Content, name);
        }
        await MoveAsync(term, to);
    }

    /// <summary>
    /// Moves <paramref name="term"/> to <paramref name="to"/> (<see cref="TermAdding.MoveAsync"/>): another group asks
    /// nothing, another kind asks first. The page stays on the group shown.
    /// </summary>
    internal async Task MoveAsync(string term, TermPlace to)
    {
        if (_busy || _file is not { } file || Medientagger.Core.VocabularyFile.PlaceOf(file, term) is not { } from)
        {
            return;
        }
        _busy = true;
        try
        {
            var outcome = await TermAdding.MoveAsync(_session, Window.GetWindow(this), term, from, to);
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
            await LoadAsync();
            var kind = TermKinds.Kind(to, file);
            Show(TermKinds.Kind(from, file).Name == kind.Name
                ? L10n.Format(Strings.Terms_Moved, term, to.Group!.Trim())
                : Paragraphs(L10n.Format(Strings.Terms_KindChanged, term, kind.Name), TermAdding.Requeued(outcome.Added)));
        }
        finally
        {
            _busy = false;
        }
    }

    private async void NewGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy)
        {
            await AddGroupAsync(AppDialog.AskText(Window.GetWindow(this), Strings.Terms_NewGroupTitle, Strings.Terms_NewGroupText, Strings.Terms_GroupName, "",
                Strings.Terms_NewGroupCreate));
        }
    }

    /// <summary>Adds the empty group <paramref name="name"/> (null: cancelled) and shows it.</summary>
    internal Task AddGroupAsync(string? name) => name is null ? Task.CompletedTask
        : ChangeGroupAsync(path => Medientagger.Core.VocabularyFile.AddGroup(path, name), $"Group added: {name.Trim()}",
            new TermPlace(CandidateKind.Content, name.Trim()), L10n.Format(Strings.Terms_GroupAdded, name.Trim()));

    private async void RenameGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy && _shown is { Group: { } group } place && IsGroup(place))
        {
            await RenameGroupAsync(group, AppDialog.AskText(Window.GetWindow(this), L10n.Format(Strings.Terms_RenameGroupFor, group), Strings.Terms_RenameGroupText,
                Strings.Terms_GroupName, group, Strings.Terms_RenameGroup));
        }
    }

    /// <summary>Renames <paramref name="group"/> to <paramref name="name"/> (null: cancelled) and shows it.</summary>
    internal Task RenameGroupAsync(string group, string? name) => name is null || name.Trim() == group ? Task.CompletedTask
        : ChangeGroupAsync(path => Medientagger.Core.VocabularyFile.RenameGroup(path, group, name), $"Group renamed: {group} -> {name.Trim()}",
            new TermPlace(CandidateKind.Content, name.Trim()), L10n.Format(Strings.Terms_GroupRenamed, group, name.Trim()));

    private async void RemoveGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy && _shown is { Group: { } group } place && IsGroup(place))
        {
            await RemoveGroupAsync(group);
        }
    }

    /// <summary>Deletes the empty group <paramref name="group"/>; one with terms is refused with a line that says so.</summary>
    internal Task RemoveGroupAsync(string group) =>
        ChangeGroupAsync(path => Medientagger.Core.VocabularyFile.RemoveGroup(path, group), $"Group removed: {group}", null,
            L10n.Format(Strings.Terms_GroupRemoved, group));

    /// <summary>A change of the groups (<see cref="TermAdding.ChangeGroupsAsync"/>); then <paramref name="show"/> is shown (null: the first group).</summary>
    private async Task ChangeGroupAsync(Action<string> write, string logLine, TermPlace? show, string done)
    {
        if (_busy || _held)
        {
            return;
        }
        _busy = true;
        try
        {
            if (await TermAdding.ChangeGroupsAsync(_session, write, logLine) is { } refused)
            {
                ShowLine(refused);
                return;
            }
            if (show is null)
            {
                _shown = null;
            }
            await LoadAsync();
            if (show is not null)
            {
                SelectList(show);
            }
            else if (_choices is { Count: > 0 } choices)
            {
                ShowGroup(choices[0].Place!);
            }
            Show(done);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>"Open file": the term list in the editor (full path), for what the page does not change.</summary>
    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Context is not { } ctx)
        {
            return;
        }
        var psi = new ProcessStartInfo(WindowsPrograms.Notepad) { UseShellExecute = false }; // full path
        psi.ArgumentList.Add(ctx.VocabularyFile);
        try
        {
            SetupPage.StartProcess(psi)?.Dispose();
            _session.Log.Info("Terms", "Term list opened in the editor");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowLine(Strings.Terms_OpenFailed);
            _session.Log.Warn("Terms", "Term list not opened: " + ex.Message);
        }
    }
}

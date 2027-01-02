using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>One file of the folder selection in the list; its tags as far as known locally (for the search).</summary>
public sealed class FileRow : INotifyPropertyChanged
{
    private string? _key;

    public FileRow(CatalogFile file, FileResult? result, IEnumerable<string> ai, IEnumerable<string> manual)
    {
        File = file;
        Result = result;
        Ai = [.. ai];
        Manual = [.. manual];
        Summary = Describe();
    }

    public CatalogFile File { get; }

    /// <summary>The latest analysis (null = not analysed yet).</summary>
    public FileResult? Result { get; }

    public List<string> Ai { get; }

    public List<string> Manual { get; }

    /// <summary>The current sentence of the models (null: none, or the descriptions are off).</summary>
    public string? ModelSentence { get; init; }

    /// <summary>The user marked <see cref="ModelSentence"/> wrong.</summary>
    public bool SentenceWrong { get; set; }

    /// <summary>The user's own sentence (null: none).</summary>
    public string? OwnSentence { get; set; }

    /// <summary>The own sentence is not in Nextcloud yet.</summary>
    public bool OwnWaiting { get; set; }

    /// <summary>The sentence the page shows and searches: the user's own, else the models'.</summary>
    public string? Sentence => OwnSentence ?? ModelSentence;

    public string Name => File.RemotePath[(File.RemotePath.LastIndexOf('/') + 1)..];

    public string Path => File.RemotePath;

    public string Folder => File.RemotePath.LastIndexOf('/') is var cut and > 0 ? File.RemotePath[..cut] : "/";

    /// <summary>"2 own tags" - computed when the row is built or changed, in the page's language: a getter that translated
    /// would run when WPF evaluates the binding, possibly with another culture.</summary>
    public string Summary { get; private set; }

    private string Describe() => Manual.Count == 0 ? "" : L10n.Plural(Manual.Count, Strings.Files_RowManual_One, Strings.Files_RowManual_Other);

    /// <summary>Every word must be in the path, one of the tags or the sentence (letter case ignored).</summary>
    public bool Matches(IReadOnlyList<string> words, bool onlyMine)
    {
        if (onlyMine && Manual.Count == 0)
        {
            return false;
        }
        _key ??= string.Join('\n', Ai.Concat(Manual).Prepend(Path).Append(Sentence ?? ""));
        return words.All(w => _key.Contains(w, StringComparison.CurrentCultureIgnoreCase));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Changed()
    {
        _key = null;
        Summary = Describe();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
    }

    public override string ToString() => $"{Name} {Summary}".TrimEnd(); // UI Automation name
}

/// <summary>
/// "Dateien": every photo and video of the folder selection, searchable by name, folder, tag and
/// sentence; the chosen file shows its preview (decoded locally, never leaves the PC), its tags - from the analysis, the
/// user's own ones and those set in Nextcloud - and its sentence (<see cref="SentencePanel"/>). Own tags are added here
/// (free words, vocabulary suggestions) and go to the server at once as manual tags (or later automatically,
/// <see cref="ManualTagSync"/>). Only tags this program set can be removed here (<see cref="ManualTags"/>). In the view
/// "Alle Funktionen" the models' sentence can be marked wrong (it comes off Nextcloud at once) and, with the switch
/// "Eigene Beschreibungen", replaced by the user's own; in "Einfach" it is only shown.
/// </summary>
public partial class FilesPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly PreviewCache _previews;
    private readonly DispatcherTimer _searchDelay;
    private List<FileRow> _rows = [];
    private readonly List<Button> _removeButtons = [];
    private Vocabulary? _vocab;
    private IReadOnlyList<string> _terms = [];
    private int _shown; // counts the files shown: an answer for an earlier one is dropped
    private bool _loading;

    /// <summary>The list is being loaded (the page bench waits for it).</summary>
    internal bool IsLoading => _loading;

    /// <summary>A typed search not applied yet (the short pause runs; the page bench waits for it).</summary>
    internal bool SearchPending => _searchDelay.IsEnabled;

    private bool _busy;

    private readonly Action<string> _navigate;

    public FilesPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        _previews = new PreviewCache(session, "Files");
        InitializeComponent();
        _searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchDelay.Tick += (_, _) =>
        {
            _searchDelay.Stop();
            ApplyFilter();
        };
        _session.ManualSync.Changed += OnSynced;
        SentenceHost.WrongChanged += MarkSentenceAsync;
        SentenceHost.Saving += text => ChangeOwnSentenceAsync(text);
        SentenceHost.UsingModel += () => ChangeOwnSentenceAsync(null);
        // the file list as wide as the user left it (like the review page); the file view keeps its MinWidth by itself
        if (session.Settings.FilesListWidth is { } width && width >= ListColumn.MinWidth)
        {
            ListColumn.Width = new GridLength(width);
        }
    }

    public void Detach() => _session.ManualSync.Changed -= OnSynced;

    private void ListSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => KeepListWidth();

    /// <summary>Remembers the width of the file list for this PC (settings.json).</summary>
    internal void KeepListWidth()
    {
        _session.Settings.FilesListWidth = Math.Round(ListColumn.ActualWidth);
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.Log.Warn("Files", "Width of the file list not saved: " + ex.Message);
        }
    }

    /// <summary>The navigation target that opens this page searching for <paramref name="words"/> ("files#search:beach").</summary>
    public static string SearchTarget(string words) => "files#" + SearchSection + words;

    private const string SearchSection = "search:";

    /// <summary>
    /// "search:…" (Enter in the search of the page "Start"): the list filtered by these words over all files, the filter
    /// "only own tags" off. The search box filters as when typed (also once the files have loaded).
    /// </summary>
    public void ShowSection(string section)
    {
        if (!section.StartsWith(SearchSection, StringComparison.Ordinal))
        {
            return;
        }
        OnlyMine.IsChecked = false;
        SearchBox.Text = section[SearchSection.Length..];
        SearchBox.CaretIndex = SearchBox.Text.Length;
    }

    public async void OnShown()
    {
        if (_loading)
        {
            return;
        }
        _loading = true;
        try
        {
            await LoadAsync();
        }
        finally
        {
            _loading = false;
        }
        await _session.ManualSync.RunAsync(); // own tags still waiting for the server: try now
    }

    /// <summary>
    /// The file shown on the right. It stays while a search leaves it out of the list and is chosen again in the list when
    /// it comes back; only another row (or the user's own deselection) changes it. Were the list's selection the file, a
    /// search that left it out for a moment (a typo) would lose it, and after a search that kept it the list would stand
    /// at the top with the chosen row out of view (tests\ui\files.ps1 part C).
    /// </summary>
    private FileRow? _chosen;

    /// <summary>The list is being swapped by a search: its selection events are not the user's.</summary>
    private bool _filtering;

    private FileRow? Current => _chosen;

    private async Task LoadAsync()
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            ShowProblem(_session.Problem ?? Strings.Common_NoConfig);
            return;
        }
        ListInfo.Text = Strings.Files_Loading;
        try
        {
            var log = _session.Log;
            var (rows, vocab) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var files = FileSelection.InFolders(c.Files(), ctx.Config).Where(f => ctx.Config.Files.Knows(f.RemotePath)).OrderBy(f => f.RemotePath, StringComparer.Ordinal).ToList(); // manual tags: every file of a format switched on
                var ids = files.Select(f => f.Id).ToList();
                var results = c.Results(ids);
                var wrong = c.WrongTags(ids);
                var manual = c.MissingTags(ids);
                // the sentences only while the descriptions are on (like the review view)
                var version = ctx.DescriptionVersion;
                IReadOnlyDictionary<long, string> sentences = version is null ? new Dictionary<long, string>() : c.CurrentDescriptions(ids, version);
                IReadOnlyDictionary<long, string> own = version is null ? new Dictionary<long, string>() : c.OwnDescriptions(ids);
                IReadOnlyDictionary<long, (string Text, bool Wrong)> judged = version is null ? new Dictionary<long, (string, bool)>() : c.DescriptionReviews(ids);
                var waiting = version is null ? [] : c.PendingOwnDescriptions().Select(p => p.File).ToHashSet();
                List<FileRow> list = [.. files.Select(f =>
                {
                    var r = results.GetValueOrDefault(f.Id);
                    var w = wrong.GetValueOrDefault(f.Id);
                    var model = sentences.TryGetValue(f.Id, out var s) && s.Length > 0 ? s : null;
                    return new FileRow(f, r, r?.Tags.Where(t => w?.Contains(t) != true) ?? [], manual.GetValueOrDefault(f.Id) ?? new HashSet<string>())
                    {
                        ModelSentence = model,
                        SentenceWrong = model is not null && judged.TryGetValue(f.Id, out var j) && j.Text == model && j.Wrong,
                        OwnSentence = own.GetValueOrDefault(f.Id),
                        OwnWaiting = waiting.Contains(f.Id),
                    };
                })];
                Vocabulary? v = null;
                try
                {
                    v = ctx.LoadVocabulary();
                }
                catch (Exception e) when (e is ConfigException or IOException or System.Text.Json.JsonException)
                {
                    log.Warn("Files", "Vocabulary not readable (tags without suggestions): " + e.Message);
                }
                return (list, v);
            });
            _vocab = vocab;
            _terms = vocab is null ? [] : ReviewInput.Terms(vocab);
            ComboEntries.Set(TagInput, _terms); // unchanged: a tag being typed keeps its open suggestions
            _rows = rows;
            if (_rows.Count == 0)
            {
                ShowEmpty();
                return;
            }
            ProblemBox.Visibility = EmptyBox.Visibility = Visibility.Collapsed;
            MainArea.Visibility = Visibility.Visible;
            ApplyFilter();
            if (_chosen is { } chosen)
            {
                // the row of the chosen file is a new one now (the view or the switch may have changed); a text box open
                // for its own sentence stays with what is typed
                BuildSentence(chosen, sameFile: true);
            }
            await ShowPendingAsync();
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            ShowProblem(Strings.Review_DbUnreadable);
            _session.Log.Error("Files", "Database not readable", e);
        }
    }

    /// <summary>No file in the folder selection: the way to choose folders.</summary>
    private void ShowEmpty()
    {
        ProblemBox.Visibility = MainArea.Visibility = PendingBox.Visibility = Visibility.Collapsed;
        EmptyBox.Visibility = Visibility.Visible;
    }

    /// <summary>Nothing to show: no Nextcloud account, not set up, database not readable.</summary>
    private void ShowProblem(string problem)
    {
        ProblemText.Text = problem;
        ProblemBox.Visibility = Visibility.Visible;
        EmptyBox.Visibility = MainArea.Visibility = PendingBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>The result of adding or removing a tag in a box of the given style (SuccessBox, InfoBox, CriticalBox);
    /// "" hides the box.</summary>
    private void ShowResult(string text, string box = "InfoBox")
    {
        TagInfo.Text = text;
        TagInfoBox.Style = (Style)FindResource(box);
        TagInfoBox.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void OnlyMine_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var words = SearchBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var onlyMine = OnlyMine.IsChecked == true;
        var shown = _rows.Where(r => r.Matches(words, onlyMine)).ToList();
        // the chosen file in the new list (by id: the rows are built anew when the page loads again)
        var again = _chosen is { } chosen ? shown.Find(r => r.File.Id == chosen.File.Id) : null;
        _filtering = true;
        try
        {
            // a fresh selection in the new list instead of the one WPF carries over (see _chosen)
            FileList.SelectedItem = null;
            FileList.ItemsSource = shown;
            if (again is not null)
            {
                _chosen = again;
                FileList.SelectedItem = again;
            }
        }
        finally
        {
            _filtering = false;
        }
        CountText.Text = L10n.Format(Strings.Files_Count, shown.Count, _rows.Count);
        ListInfo.Text = shown.Count == 0 ? Strings.Files_NothingFound : "";
        if (again is not null)
        {
            FileList.ScrollIntoView(again); // once the new rows are built
        }
    }

    private async void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filtering)
        {
            return; // a search swaps the list; the chosen file stays (ApplyFilter)
        }
        _shown++;
        if (FileList.SelectedItem is not FileRow row)
        {
            _chosen = null; // the user's own deselection (Ctrl+click)
            ShowNoFile();
            return;
        }
        _chosen = row;
        FileList.ScrollIntoView(row);
        FileArea.Visibility = Visibility.Visible;
        ChooseInfo.Visibility = Visibility.Collapsed;
        FileName.Text = row.Name;
        var kind = row.File.Kind == MediaKind.Video ? L10n.Format(Strings.Review_TypeVideo, AnalysisRunner.VideoFrameCount) : Strings.Review_TypeImage;
        // a video says so (and how many frames the AI saw); for a picture the recognised type says enough ("Foto · … Foto")
        var recognised = row.Result?.ImageType ?? Strings.Review_TypeUnclear;
        FileMeta.Text = row.Result is null ? L10n.Format(Strings.Files_KindNew, kind)
            : row.File.Kind == MediaKind.Video ? L10n.Format(Strings.Files_Kind, kind, recognised)
            : L10n.Format(Strings.Files_KindImage, recognised);
        FilePath.Text = row.Path;
        FilePath.ToolTip = row.Path;
        TagInput.Text = "";
        ShowResult("");
        BuildSentence(row);

        FrameView.ItemsSource = null;
        FrameInfo.Text = Strings.Review_LoadingPreview;
        var preview = _previews.Get(row.File);
        await ShowTagsAsync(row);
        var (frames, error) = await preview;
        if (Current != row)
        {
            return; // the user moved on meanwhile
        }
        FrameView.ItemsSource = PreviewFrame.Of(frames);
        FrameInfo.Text = error is null ? "" : L10n.Format(Strings.Review_NoPreview, error);
    }

    private void ClearChoice_Click(object sender, RoutedEventArgs e) => ClearChoice();

    /// <summary>No file chosen any more (✕ next to the name or Esc; otherwise a chosen file stays until another one is
    /// chosen). A later search does not bring it back.</summary>
    private void ClearChoice()
    {
        _chosen = null; // on purpose: a later search does not bring it back
        _shown++; // answers still coming for the file shown so far are dropped
        _filtering = true;
        try
        {
            FileList.SelectedItem = null;
        }
        finally
        {
            _filtering = false;
        }
        ShowNoFile();
    }

    private void ShowNoFile()
    {
        FileArea.Visibility = Visibility.Collapsed;
        ChooseInfo.Visibility = Visibility.Visible;
    }

    /// <summary>The tags of the file: first as known locally (no waiting), then with the server's answer.</summary>
    private async Task ShowTagsAsync(FileRow row)
    {
        var generation = ++_shown;
        bool Stale() => generation != _shown || Current != row;
        var ctx = _session.Context;
        try
        {
            var local = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return new ManualTags(c, null).LocalTags(row.File);
            });
            if (Stale())
            {
                return;
            }
            BuildChips(row, local);
            var token = ctx is null ? null : Token(ctx);
            if (ctx is null || token is null)
            {
                ServerInfo.Text = Strings.Files_ServerNoToken;
                return;
            }
            ServerInfo.Text = Strings.Files_ServerLoading;
            await Task.Delay(150); // arrow keys through the list: ask only for the file the user stops at
            if (Stale())
            {
                return;
            }
            var view = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = new ServerClient(ctx.Account.Url, token, retries: 0);
                return await new ManualTags(c, client).LoadAsync(row.File);
            });
            if (Stale())
            {
                return;
            }
            BuildChips(row, view.Tags);
            ServerInfo.Text = view.Server switch
            {
                ServerView.Known => "",
                ServerView.NotSynced => Strings.Files_ServerNotSynced,
                ServerView.TokenRejected => Strings.Files_ServerTokenRejected,
                ServerView.NoToken => Strings.Files_ServerNoToken,
                _ => Strings.Files_ServerUnreachable,
            };
            if (view.Server == ServerView.Unreachable)
            {
                _session.Log.Warn("Files", "Server not reachable: " + view.Error); // the window shows only the translated text
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            ServerInfo.Text = Strings.Review_DbUnreadable;
            _session.Log.Error("Files", "Tags not readable", e);
        }
    }

    /// <summary>The groups of tags in the order they are shown: heading and tool tip of the chips (what ✕ does).</summary>
    private static readonly (FileTagOrigin Origin, FileTagState? State, Func<string> Heading, Func<string> Tip)[] Groups =
    [
        (FileTagOrigin.Ai, FileTagState.OnServer, () => Strings.Files_GroupAi, () => Strings.Files_TipAi),
        (FileTagOrigin.Ai, FileTagState.WaitsForRun, () => Strings.Files_GroupAiWaits, () => Strings.Files_TipAiWaits),
        (FileTagOrigin.Manual, FileTagState.OnServer, () => Strings.Files_GroupManual, () => Strings.Files_TipManual),
        (FileTagOrigin.Manual, FileTagState.Pending, () => Strings.Files_GroupPending, () => Strings.Files_TipPending),
        (FileTagOrigin.Elsewhere, null, () => Strings.Files_GroupElsewhere, () => Strings.Files_TipElsewhere),
    ];

    /// <summary>
    /// The tags of the file, one group per origin (a heading per group instead of "AI · not uploaded yet" on every
    /// chip). A chip holds the tag and, if this program set it, ✕ to remove it; a long tag wraps inside its chip.
    /// UI Automation: "Tag{n}" (its group as item status) and "Remove{n}", numbered in the order shown.
    /// </summary>
    private void BuildChips(FileRow row, IReadOnlyList<FileTag> tags)
    {
        TagPanel.Children.Clear();
        _removeButtons.Clear();
        var n = 0;
        foreach (var (origin, state, heading, tip) in Groups)
        {
            var group = tags.Where(t => t.Origin == origin && (state is null || t.State == state)).ToList();
            if (group.Count == 0)
            {
                continue;
            }
            TagPanel.Children.Add(new TextBlock { Text = heading(), Style = (Style)FindResource("Caption") });
            var chips = Spacing.Apply(new WrapPanel(), Spacing.Under);
            foreach (var t in group)
            {
                n++;
                var id = n.ToString(CultureInfo.InvariantCulture);
                var text = new TextBlock { Text = t.Tag, Style = (Style)FindResource("Body"), VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAutomationId(text, "Tag" + id);
                AutomationProperties.SetItemStatus(text, heading()); // also for screen readers
                var content = new Grid();
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                content.Children.Add(text);
                if (t.Removable)
                {
                    var remove = new Button { Style = (Style)FindResource("ChipRemove"), ToolTip = tip() };
                    Grid.SetColumn(remove, 1);
                    AutomationProperties.SetAutomationId(remove, "Remove" + id);
                    AutomationProperties.SetName(remove, L10n.Format(Strings.Files_RemoveName, t.Tag));
                    var tag = t.Tag;
                    remove.Click += async (_, _) => await RemoveAsync(row, tag);
                    content.Children.Add(remove);
                    _removeButtons.Add(remove);
                }
                var chip = new Border
                {
                    Child = content,
                    CornerRadius = new CornerRadius(16),
                    Padding = new Thickness(12, 4, t.Removable ? 4 : 12, 4),
                    BorderThickness = new Thickness(1),
                    ToolTip = tip(),
                };
                Spacing.Apply(chip, Spacing.Chip);
                chip.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                chip.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                chips.Children.Add(chip);
            }
            TagPanel.Children.Add(chips);
        }
        NoTags.Visibility = tags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Add_Click(object sender, RoutedEventArgs e) => await AddAsync();

    private async Task AddAsync()
    {
        var ctx = _session.Context;
        if (Current is not { } row || ctx is null || _busy)
        {
            return;
        }
        var typed = TagInput.Text;
        if (string.IsNullOrWhiteSpace(typed))
        {
            return;
        }
        if ((_vocab is null ? ReviewInput.NormalizeMissing(typed, _terms) : ReviewInput.NormalizeMissing(typed, _vocab)) is not { } tag)
        {
            ShowResult(L10n.Format(Strings.Review_InvalidTag, typed.Trim(), Vocabulary.MaxLength), "CriticalBox");
            return;
        }
        var token = Token(ctx);
        SetBusy(true);
        try
        {
            var (outcome, error) = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = token is null ? null : new ServerClient(ctx.Account.Url, token);
                return await new ManualTags(c, client).AddAsync(row.File, tag, DateTimeOffset.UtcNow);
            });
            ShowResult(L10n.Format(outcome switch
            {
                AddOutcome.Uploaded => Strings.Files_Uploaded,
                AddOutcome.Pending => token is null ? Strings.Files_PendingNoToken : Strings.Files_Pending, // without a token it never goes up
                _ => Strings.Files_AlreadyThere,
            }, tag), outcome == AddOutcome.AlreadyThere ? "InfoBox" : "SuccessBox");
            if (outcome != AddOutcome.AlreadyThere)
            {
                TagInput.Text = "";
                if (!row.Manual.Contains(tag, StringComparer.OrdinalIgnoreCase))
                {
                    row.Manual.Add(tag);
                }
                row.Changed();
                _session.Log.Info("Files", $"Own tag '{tag}' for {row.Path}: " +
                    (outcome == AddOutcome.Uploaded ? "uploaded" : "waiting for the server" + (error is null ? "" : $" ({error})")));
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            _session.Log.Error("Files", "Own tag not saved", e);
            ShowResult(Strings.Common_NotSaved, "CriticalBox"); // the details are in the log
        }
        finally
        {
            SetBusy(false);
        }
        if (Current == row)
        {
            await ShowTagsAsync(row);
        }
        await ShowPendingAsync();
    }

    private async Task RemoveAsync(FileRow row, string tag)
    {
        var ctx = _session.Context;
        if (ctx is null || _busy)
        {
            return;
        }
        var token = Token(ctx);
        SetBusy(true);
        try
        {
            var (outcome, error) = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = token is null ? null : new ServerClient(ctx.Account.Url, token);
                return await new ManualTags(c, client).RemoveAsync(row.File, tag, DateTimeOffset.UtcNow);
            });
            var (text, box) = outcome switch
            {
                RemoveOutcome.Removed => (L10n.Format(Strings.Files_Removed, tag), "SuccessBox"),
                RemoveOutcome.NotUploaded => (L10n.Format(Strings.Files_NotUploaded, tag), "SuccessBox"),
                RemoveOutcome.TakenOver => (L10n.Format(Strings.Files_TakenOver, tag), "InfoBox"),
                RemoveOutcome.NotOurs => (L10n.Format(Strings.Files_NotOurs, tag), "InfoBox"),
                _ => (token is null ? L10n.Format(Strings.Files_RemoveNoToken, tag) : L10n.Format(Strings.Files_RemoveFailed, tag), "CriticalBox"),
            };
            ShowResult(text, box);
            if (outcome is not (RemoveOutcome.Removed or RemoveOutcome.NotUploaded or RemoveOutcome.TakenOver or RemoveOutcome.NotOurs) && error is not null)
            {
                _session.Log.Warn("Files", $"Tag '{tag}' not removed: {error}"); // the window shows only the translated text
            }
            if (outcome is RemoveOutcome.Removed or RemoveOutcome.NotUploaded or RemoveOutcome.TakenOver)
            {
                row.Manual.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                if (outcome != RemoveOutcome.TakenOver)
                {
                    row.Ai.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
                }
                row.Changed();
            }
            _session.Log.Info("Files", $"Tag '{tag}' of {row.Path}: {outcome}" + (error is null ? "" : $" ({error})"));
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Files", "Tag not removed", e);
            ShowResult(Strings.Common_NotSaved, "CriticalBox"); // the details are in the log
        }
        finally
        {
            SetBusy(false);
        }
        if (Current == row)
        {
            await ShowTagsAsync(row);
        }
        await ShowPendingAsync();
    }

    /// <summary>
    /// The file's sentence under its tags: the user's own one, else the models'. View "Einfach": only to read (a sentence
    /// marked wrong not at all - it is not in Nextcloud); "Alle Funktionen": the models' sentence to mark wrong, with the
    /// switch "Eigene Beschreibungen" also "Bearbeiten".
    /// </summary>
    private void BuildSentence(FileRow row, string? info = null, bool sameFile = false)
    {
        var ctx = _session.Context;
        var all = _session.View == AppView.All;
        var editable = all && ctx is { DescriptionVersion: not null } && ctx.Config.Analysis.OwnDescriptions;
        SentenceHost.Show(row.OwnSentence is { } own
                ? new SentenceView(own, Own: true, Markable: false, Wrong: false, editable, row.OwnWaiting, _session.ManualSync.OwnDescriptionsNeedServerApp)
            : row.ModelSentence is { } text && (all || !row.SentenceWrong) ? new SentenceView(text, Own: false, Markable: all, row.SentenceWrong, editable)
            : null, info, sameFile);
    }

    /// <summary>
    /// The models' sentence marked wrong: it comes off Nextcloud at once (<see cref="ManualTags.MarkDescriptionWrongAsync"/>,
    /// nothing changes without the server's answer); marked right again: only the mark goes.
    /// </summary>
    private async Task MarkSentenceAsync(bool wrong)
    {
        var ctx = _session.Context;
        if (Current is not { ModelSentence: { } text } row || ctx is null || _busy)
        {
            if (Current is { } shown)
            {
                BuildSentence(shown); // the stored state again
            }
            return;
        }
        var token = wrong ? Token(ctx) : null;
        string info;
        SetBusy(true);
        try
        {
            if (wrong)
            {
                var (outcome, error) = await Task.Run(async () =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    using var client = token is null ? null : new ServerClient(ctx.Account.Url, token);
                    return await new ManualTags(c, client).MarkDescriptionWrongAsync(row.File, text, DateTimeOffset.UtcNow);
                });
                row.SentenceWrong = outcome != RemoveOutcome.Failed;
                info = outcome switch
                {
                    RemoveOutcome.Removed => Strings.Files_SentenceRemoved,
                    RemoveOutcome.NotUploaded => Strings.Files_SentenceMarked,
                    _ => token is null ? Strings.Files_SentenceNoToken : Strings.Files_SentenceFailed,
                };
                _session.Log.Info("Files", $"Sentence of {row.Path} marked wrong: {outcome}" + (error is null ? "" : $" ({error})"));
            }
            else
            {
                await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    c.SetDescriptionReview(row.File.Id, text, false, DateTimeOffset.UtcNow);
                });
                row.SentenceWrong = false;
                info = Strings.Files_SentenceUnmarked;
                _session.Log.Info("Files", $"Sentence of {row.Path} no longer marked wrong");
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Files", "Mark of the description not saved", e);
            info = "✗ " + Strings.Common_NotSaved; // the details are in the log
        }
        finally
        {
            SetBusy(false);
        }
        if (Current == row)
        {
            BuildSentence(row, info);
        }
    }

    /// <summary>"Übernehmen" (<paramref name="text"/>) or "Beschreibung der KI verwenden" (null): the user's own sentence of
    /// the chosen file, sent to Nextcloud at once (or later automatically).</summary>
    private async Task ChangeOwnSentenceAsync(string? text)
    {
        if (Current is not { } row || _busy)
        {
            return;
        }
        var info = "✓ " + (text is null ? Strings.Sentence_UsingModel : Strings.Sentence_Saved);
        var saved = false;
        SetBusy(true);
        try
        {
            await OwnSentences.SaveAsync(_session, row.File.Id, text, "Files");
            row.OwnSentence = text;
            row.OwnWaiting = text is not null;
            row.Changed(); // the search looks at the sentence shown
            saved = true;
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Error("Files", "Own sentence not saved", e);
            info = "✗ " + Strings.Common_NotSaved;
        }
        finally
        {
            SetBusy(false);
        }
        BuildSentence(row, info);
        if (saved)
        {
            await _session.ManualSync.RunAsync(); // to Nextcloud now (or later automatically)
            if (Current == row && text is not null)
            {
                row.OwnWaiting = await OwnSentences.WaitingAsync(row.File.Id);
                BuildSentence(row, info);
            }
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SentenceHost.IsEnabled = !busy;
        AddButton.IsEnabled = !busy;
        foreach (var b in _removeButtons)
        {
            b.IsEnabled = !busy;
        }
    }

    /// <summary>The automatic upload of waiting tags ran: show the new state.</summary>
    private async void OnSynced()
    {
        await ShowPendingAsync();
        if (Current is { } row && !_busy)
        {
            await ShowTagsAsync(row);
        }
    }

    private async Task ShowPendingAsync()
    {
        try
        {
            var n = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return c.PendingManualCount();
            });
            // without a token nothing goes up by itself: the line says what is missing
            var noToken = _session.Context is not { } ctx || Token(ctx) is null;
            PendingInfo.Text = n == 0 ? ""
                : noToken ? L10n.Plural(n, Strings.Files_PendingNoToken_One, Strings.Files_PendingNoToken_Other)
                : L10n.Plural(n, Strings.Files_Pending_One, Strings.Files_Pending_Other);
            PendingBox.Visibility = n == 0 || MainArea.Visibility != Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            _session.Log.Warn("Files", "Waiting own tags not countable: " + e.Message);
        }
    }

    /// <summary>"Choose folders" on the empty page: the folder selection, where its files come from.</summary>
    private void EmptyToFolders_Click(object sender, RoutedEventArgs e) => _navigate("folders");

    private string? Token(AppContextInfo ctx)
    {
        try
        {
            return _session.Vault.Load(ctx.Account.Url);
        }
        catch (CredentialException)
        {
            return null;
        }
    }

    private async void Page_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Esc clears the choice - unless it closes the open suggestions of the tag input first or cancels the editing of
        // the sentence (the text box takes it)
        if (e.Key == Key.Escape && _chosen is not null && !TagInput.IsDropDownOpen && !SentenceHost.IsEditing)
        {
            e.Handled = true;
            ClearChoice();
            return;
        }
        if (e.Key == Key.Enter && TagInput.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            await AddAsync();
        }
    }
}

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>One group or list of the term list, for the two choice boxes of the page.</summary>
public sealed record TermListChoice(string Label, TermPlace Place)
{
    public override string ToString() => Label; // UI Automation name of the entry (the box shows Label)
}

/// <summary>
/// A term as the page lists it: the term and a line about it (files with it as an AI tag, blocked, its list). A class
/// with reference equality, not a record: UI Automation keeps the peers of list items by equality, so the equal rows of
/// a list shown again would keep the peers of the old rows, without the rows' buttons.
/// </summary>
public sealed class TermListRow(string term, string note)
{
    public string Term { get; } = term;

    public string Note { get; } = note;

    /// <summary>What UI Automation names the row (a screen reader reads it).</summary>
    public override string ToString() => Term + ", " + Note;
}

/// <summary>
/// A word of the descriptions that is no term (<see cref="TermGaps"/>), with its line and the names of its two buttons for
/// screen readers (built with the list). A class with reference equality, like <see cref="TermListRow"/>.
/// </summary>
public sealed class TermGapRow(string word, string note)
{
    public string Word { get; } = word;

    public string Note { get; } = note;

    public string FillName { get; } = L10n.Format(Strings.Terms_GapFillName, word);

    public string HideName { get; } = L10n.Format(Strings.Terms_GapHideName, word);

    public override string ToString() => Word + ", " + Note;
}

/// <summary>
/// The term list of the tag language in the app ("All functions"): add a term to a group or list and remove one. Before
/// adding, the page counts the files the change would analyse again and asks if there are any; before removing a term
/// that is an AI tag somewhere, it asks with the number of files and of those in Nextcloud. Removing here is the
/// consent the overview otherwise asks for. Both are refused while a run is active, and while terms are missing from
/// the file (that is decided on the overview first). Renaming, moving and other words stay in the file.
/// </summary>
public partial class TermListPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly Action<string>? _navigate;
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Vocabulary? _file;
    private IReadOnlyDictionary<string, (int Files, int OnServer)> _use = new Dictionary<string, (int, int)>();
    private bool _busy;
    private bool _filling;

    public TermListPage(AppSession session, Action<string>? navigate = null)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        _searchDelay.Tick += (_, _) => ShowRows();
    }

    public async void OnShown() => await LoadAsync();

    /// <summary>An add or remove is being asked about or saved.</summary>
    internal bool Busy => _busy;

    /// <summary>The groups (file order), then the meme topics and the three kinds of names.</summary>
    internal static List<TermListChoice> Choices(Vocabulary v) =>
    [
        .. v.Categories.Keys.Select(g => new TermListChoice(g, new TermPlace(CandidateKind.Content, g))),
        new(Strings.Terms_PlaceTopic, new TermPlace(CandidateKind.Topic)),
        new(Strings.Approvals_KindFranchise, new TermPlace(CandidateKind.Franchise)),
        new(Strings.Approvals_KindCelebrity, new TermPlace(CandidateKind.Celebrity)),
        new(Strings.Approvals_KindTemplate, new TermPlace(CandidateKind.Template)),
    ];

    private static IReadOnlyList<string> TermsOf(Vocabulary v, TermPlace place) => place.Kind switch
    {
        CandidateKind.Content => v.Categories.GetValueOrDefault(place.Group!) ?? [],
        CandidateKind.Topic => v.MemeTopics,
        CandidateKind.Franchise => v.Franchises,
        CandidateKind.Celebrity => v.Celebrities,
        _ => v.MemeTemplates,
    };

    /// <summary>The area of the setup card "Analysis" that switches these terms off, or null.</summary>
    private static AnalysisArea? AreaOf(Vocabulary v, TermPlace place) => place.Kind switch
    {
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
            var (file, use, held, gaps) = await Task.Run(() =>
            {
                var pipe = ctx.CreatePipeline();
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var s = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log); // the file as it is now counts
                // the words of the descriptions that are no term - only while descriptions are made
                var gaps = ctx.DescriptionVersion is { } version
                    ? TermGaps.Find(TermGaps.Sentences(c, RunController.InSelection(c, ctx.Config), version, pipe.Vocabulary), pipe.Vocabulary)
                    : null;
                return (ctx.LoadVocabularyFile(), c.TermUse(), s.Held, gaps);
            });
            _file = file;
            _use = use;
            Subtitle.Text = L10n.Format(Strings.Terms_Subtitle, ModelPrompts.For(ctx.Config.Analysis.TagLanguage).Name); // as the setup names it
            var shown = (ShowPlace.SelectedItem as TermListChoice)?.Place;
            var added = (AddPlace.SelectedItem as TermListChoice)?.Place;
            var choices = Choices(file);
            _filling = true;
            try
            {
                ShowPlace.ItemsSource = choices;
                AddPlace.ItemsSource = choices;
                ShowPlace.SelectedItem = choices.FirstOrDefault(c => c.Place == shown) ?? choices[0];
                AddPlace.SelectedItem = choices.FirstOrDefault(c => c.Place == added) ?? choices[0];
            }
            finally
            {
                _filling = false;
            }
            ListInfo.Text = L10n.Format(Strings.Terms_ListInfo, choices.Sum(c => TermsOf(file, c.Place).Count));
            TextLink.Show(ApprovalsNote, Strings.Terms_ApprovalsNote, Strings.Terms_ToApprovals, "approvals", _navigate, "TermApprovalsLink");
            ShowRows();
            ShowGaps(gaps, file.NotSuggested);
            if (held)
            {
                ShowProblem(Strings.Terms_Held, Strings.Terms_ToOverview, "overview");
            }
            else
            {
                ProblemBox.Visibility = Visibility.Collapsed;
            }
            Cards.IsEnabled = !held;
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
            ShowProblem(ErrorText.Line(e, Strings.Run_VocabularyUnreadable), null, null);
            Cards.Visibility = Visibility.Collapsed;
            _session.Log.Error("Terms", "Term list not readable", e);
        }
    }

    /// <summary>"gaps": the overview's link to the missing terms (shown once the page has loaded).</summary>
    public void ShowSection(string section)
    {
        if (section == "gaps")
        {
            _showGaps = true;
            if (!_busy && GapsCard.Visibility == Visibility.Visible)
            {
                GapsCard.BringIntoView();
            }
        }
    }

    private bool _showGaps;

    /// <summary>
    /// The card of the missing terms: shown while descriptions are made and there is a word to suggest or a word left out;
    /// without a word a line says so.
    /// </summary>
    private void ShowGaps(IReadOnlyList<TermGap>? gaps, IReadOnlyList<string> hidden)
    {
        GapsCard.Visibility = gaps is not null && (gaps.Count > 0 || hidden.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        GapList.ItemsSource = gaps?.Select(g => new TermGapRow(g.Word, g.WithoutTags == 0
            ? L10n.Plural(g.Files, Strings.Common_Files_One, Strings.Common_Files_Other)
            : L10n.Format(g.Files == 1 ? Strings.Terms_GapFiles_One : Strings.Terms_GapFiles_Other, g.Files, g.WithoutTags))).ToList();
        GapsNone.Visibility = gaps is { Count: 0 } ? Visibility.Visible : Visibility.Collapsed;
        GapsHidden.Text = hidden.Count > 0 ? L10n.Format(Strings.Terms_GapsHidden, string.Join(", ", hidden)) : "";
        GapsHidden.Visibility = GapsHiddenRow.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>"Eintragen": the word goes into the card "Begriff aufnehmen"; the user picks the group and adds it there.</summary>
    private void GapFill_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermGapRow row)
        {
            NewTerm.Text = row.Word;
            NewTerm.BringIntoView();
            NewTerm.Focus();
            NewTerm.SelectAll();
        }
    }

    /// <summary>"Nicht vorschlagen": the word is kept in the term list ("notSuggested") and left out on every PC.</summary>
    private async void GapHide_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermGapRow row && _session.Context is { } ctx)
        {
            await ChangeNotSuggestedAsync(() => Medientagger.Core.VocabularyFile.SetNotSuggested(ctx.VocabularyFile, row.Word, true));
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
                    Medientagger.Core.VocabularyFile.SetNotSuggested(ctx.VocabularyFile, w, false);
                }
            });
        }
    }

    private async Task ChangeNotSuggestedAsync(Action change)
    {
        if (_busy)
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

    private void ShowProblem(string text, string? link, string? target)
    {
        TextLink.Show(ProblemText, text, link, target, _navigate, "TermsProblemLink");
        ProblemBox.Visibility = Visibility.Visible;
    }

    /// <summary>The line under a term: files with it as an AI tag (and of those in Nextcloud), or that it is blocked.</summary>
    private string Note(string term)
    {
        if (_file is { } f && f.BlockedTerms.Contains(term, StringComparer.Ordinal))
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

    /// <summary>The chosen group or list, or with a search text the terms of every list that contain it (with their list).</summary>
    internal void ShowRows()
    {
        _searchDelay.Stop();
        if (_file is not { } v || ShowPlace.ItemsSource is not List<TermListChoice> choices)
        {
            return;
        }
        var search = SearchBox.Text.Trim();
        List<TermListRow> rows;
        string? note = null;
        string? link = null;
        if (search.Length > 0)
        {
            rows = [.. choices.SelectMany(c => TermsOf(v, c.Place)
                    .Where(t => t.Contains(search, StringComparison.CurrentCultureIgnoreCase))
                    .Select(t => new TermListRow(t, c.Label + " – " + Note(t))))
                .OrderBy(r => r.Term, StringComparer.CurrentCulture)];
            if (rows.Count == 0)
            {
                note = L10n.Format(Strings.Terms_NoneFound, search);
            }
        }
        else
        {
            var place = ((TermListChoice)ShowPlace.SelectedItem).Place;
            rows = [.. TermsOf(v, place).Order(StringComparer.CurrentCulture).Select(t => new TermListRow(t, Note(t)))];
            if (AreaOf(v, place) is { } area && _session.Context?.Config.Analysis.DisabledAreas.Contains(area) == true)
            {
                note = Strings.Terms_AreaOff;
                link = Strings.Common_ToSetting;
            }
            else if (rows.Count == 0)
            {
                note = Strings.Terms_Empty;
            }
        }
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

    private void ShowPlace_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_filling)
        {
            SearchBox.Text = ""; // a chosen list shows that list
            ShowRows();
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
        AddPlace.SelectedItem is TermListChoice choice ? AddAsync(NewTerm.Text, choice.Place) : Task.CompletedTask;

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermListRow row)
        {
            await RemoveAsync(row.Term);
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
    /// Adds <paramref name="term"/> to <paramref name="place"/>. Counts first which files it would analyse again; with
    /// any, asks with their number and the time they take.
    /// </summary>
    internal async Task AddAsync(string term, TermPlace place)
    {
        if (_busy || _session.Context is not { } ctx)
        {
            return;
        }
        if (_session.RunActive)
        {
            ShowLine(Strings.Settings_NotWhileRunning);
            return;
        }
        _busy = true;
        var name = term.Trim();
        try
        {
            var log = _session.Log;
            var (again, time) = await Task.Run(() =>
            {
                var after = ctx.CreatePipeline(ctx.VocabularyWithAdded(name, place)); // refuses an invalid or known term
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var now = ctx.CreatePipeline();
                VocabularyChanges.Apply(c, now.Vocabulary, now.Version, DateTimeOffset.UtcNow, log); // only this term counts below
                var n = VocabularyChanges.Preview(c, after.Vocabulary, after.Version);
                return (n, RunEstimate.Remaining(n, c.AnalysisTime().AverageMs));
            });
            if (again > 0)
            {
                var files = L10n.Plural(again, Strings.Common_Files_One, Strings.Common_Files_Other);
                var question = time is { } t ? L10n.Format(Strings.Terms_AddQuestion, files, RunEstimate.Text(t)) : L10n.Format(Strings.Terms_AddQuestionNoTime, files);
                if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, L10n.Format(Strings.Terms_AddQuestionTitle, name), question, Strings.Terms_Add))
                {
                    ShowLine(Strings.Settings_NothingChanged);
                    return;
                }
            }
            (int Added, int Total) queued;
            // taken after the question - the background may have started a run while it was open
            using (var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary))))
            {
                if (reservation is null)
                {
                    ShowLine(_session.Runs.BusyText);
                    return;
                }
                Medientagger.Core.VocabularyFile.Add(ctx.VocabularyFile, name, place);
                queued = await Task.Run(() =>
                {
                    var pipe = ctx.CreatePipeline();
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    var before = c.PendingReanalysis();
                    var total = VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log).Queued;
                    return (Math.Max(0, total - before), total);
                });
            }
            _session.Log.Info("Terms", $"Added: {name} ({Describe(place)}) - {queued.Added} files to analyse again");
            NewTerm.Text = "";
            await LoadAsync();
            SelectList(place);
            Show(Paragraphs(L10n.Format(Strings.Terms_Added, name), queued.Added switch
            {
                0 => Strings.Approvals_RequeuedNone,
                _ => L10n.Plural(queued.Added, Strings.Approvals_Requeued_One, Strings.Approvals_Requeued_Other),
            }));
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Terms", $"Adding {name} failed: {ex.Message}");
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
            ShowLine(Strings.Settings_NotWhileRunning);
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
                if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, L10n.Format(Strings.Terms_RemoveTitle, term), question, Strings.Terms_Remove))
                {
                    ShowLine(Strings.Settings_NothingChanged);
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
            _session.Log.Info("Terms", $"Removed: {term} ({Describe(place)}) - an AI tag on {files} files, {onServer} of them on the server");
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

    private static string Describe(TermPlace place) => place.Kind == CandidateKind.Content ? $"group {place.Group}" : place.Kind.ToString().ToLowerInvariant();

    /// <summary>Shows the list of <paramref name="place"/> (after adding to it: the new term is in view).</summary>
    private void SelectList(TermPlace place)
    {
        if (ShowPlace.ItemsSource is List<TermListChoice> choices && choices.FirstOrDefault(c => c.Place == place) is { } choice)
        {
            SearchBox.Text = "";
            ShowPlace.SelectedItem = choice;
            ShowRows();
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

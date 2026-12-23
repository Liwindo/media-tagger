using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>One name waiting for a decision (an unknown name from the analysis or an imgflip template).</summary>
public sealed class NameRow
{
    public required string Original { get; init; }

    /// <summary>Spelling the user approves (editable).</summary>
    public required string Name { get; set; }

    public int KindIndex { get; set; }

    public bool KindEditable { get; init; } = true;

    public string FilesText { get; init; } = "";

    public bool FromImgflip { get; init; }

    public override string ToString() => Original; // UI Automation name
}

/// <summary>
/// A blocked term in its list. A class with reference equality, not the term itself: UI Automation keeps the peers of
/// list items by equality, so the equal rows of a list shown again would keep the peers of the old rows, without the
/// rows' buttons.
/// </summary>
public sealed class BlockedRow(string term)
{
    public string Term { get; } = term;

    public override string ToString() => Term; // UI Automation name
}

/// <summary>
/// Approval page: unknown names the models proposed and the imgflip template list. Approving
/// writes vocabulary.json (<see cref="VocabularyFile"/>) and queues the files where a model named it
/// (<see cref="VocabularyChanges"/>); they are analysed again by the next run.
/// </summary>
public partial class ApprovalsPage : UserControl, IPage
{
    private readonly AppSession _session;
    private IReadOnlyList<string>? _imgflip; // fetched in this session (only on request)
    private bool _busy;
    private readonly Action<string>? _navigate;

    /// <param name="navigate">Opens another page (links to the setup); null: the links are left out.</param>
    public ApprovalsPage(AppSession session, Action<string>? navigate = null)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        TextLink.Show(TermsNote, Strings.Approvals_TermsNote, Strings.Approvals_ToTerms, "terms", _navigate, "ApprovalsTermsLink");
    }

    public async void OnShown() => await LoadAsync();

    private string? VocabularyPath => _session.Context is { } ctx ? ctx.VocabularyFile : null;

    private static string Paragraphs(params string[] parts) => string.Join("\n", parts.Where(p => p.Length > 0));

    private async Task LoadAsync()
    {
        if (_session.Context is not { } ctx)
        {
            // nothing to decide without the settings: only the reason
            ProblemText.Text = _session.Problem ?? Strings.Common_NoConfig;
            ProblemBox.Visibility = Visibility.Visible;
            Cards.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var vocab = ctx.LoadVocabulary(); // without blocked terms and switched-off areas
            var pending = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return Approvals.Pending(c, vocab);
            });
            PendingList.ItemsSource = pending.Select(p => new NameRow
            {
                Original = p.Name,
                Name = p.Name,
                KindIndex = (int)p.Kind,
                FilesText = L10n.Plural(p.Files, Strings.Approvals_NamedIn_One, Strings.Approvals_NamedIn_Other),
            }).ToList();
            PendingList.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var off = new[] { AnalysisArea.Franchises, AnalysisArea.Celebrities, AnalysisArea.Templates }.Where(a => !vocab.IsAreaEnabled(a)).ToList();
            TextLink.Show(PendingInfo, Paragraphs(
                pending.Count == 0 ? Strings.Approvals_NoPending : L10n.Format(Strings.Approvals_Pending, pending.Count),
                pending.Count == 0 ? "" : Strings.Approvals_NamesHow,
                off.Count > 0 ? L10n.Format(Strings.Approvals_SwitchedOff, string.Join(", ", off.Select(AnalysisLabels.Brief))) : ""),
                off.Count > 0 ? Strings.Common_ToSetting : null, "setup#analysis", _navigate, "SwitchedOffLink");
            BlockedList.ItemsSource = vocab.BlockedTerms.Order(StringComparer.CurrentCulture).Select(t => new BlockedRow(t)).ToList();
            BlockedList.Visibility = vocab.BlockedTerms.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            BlockedInfo.Text = vocab.BlockedTerms.Count == 0
                ? Strings.Approvals_NoBlocked
                : L10n.Format(Strings.Approvals_BlockedCount, vocab.BlockedTerms.Count);
            ShowImgflip(vocab);
            Cards.Visibility = Visibility.Visible;
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or ConfigException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(e, Strings.Approvals_Unreadable));
            Cards.Visibility = Visibility.Collapsed;
            _session.Log.Error("Approvals", "Approvals not readable", e);
        }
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
            ImgflipList.Visibility = Visibility.Collapsed;
            ImgflipApproveAllButton.Visibility = Visibility.Collapsed;
            return;
        }
        var fresh = Approvals.NewTemplates(_imgflip, vocab);
        ImgflipList.ItemsSource = fresh.Select(n => new NameRow { Original = n, Name = n, KindIndex = (int)NameKind.Template, KindEditable = false, FromImgflip = true }).ToList();
        ImgflipList.Visibility = fresh.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ImgflipInfo.Text = fresh.Count == 0
            ? L10n.Format(Strings.Approvals_FetchedAllDecided, _imgflip.Count)
            : L10n.Format(Strings.Approvals_Fetched, _imgflip.Count, fresh.Count);
        ImgflipApproveAllButton.Visibility = fresh.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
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
    }) + (q.Total > q.Added ? " " + L10n.Format(Strings.Approvals_QueuedTotal, q.Total) : "");

    private static string Kind(NameKind k) => k switch
    {
        NameKind.Franchise => Strings.Approvals_KindFranchise,
        NameKind.Celebrity => Strings.Approvals_KindCelebrity,
        _ => Strings.Approvals_KindTemplate,
    };

    private async void Approve_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is NameRow row)
        {
            await ApproveAsync(row);
        }
    }

    /// <summary>"Approve" on a row: writes the name into the term list and queues the files where a model named it.</summary>
    internal async Task ApproveAsync(NameRow row)
    {
        if (_busy || VocabularyPath is not { } path)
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
            var kind = (NameKind)row.KindIndex;
            var name = row.Name.Trim();
            VocabularyFile.Approve(path, name, kind, row.FromImgflip ? null : row.Original);
            var queued = await QueueAsync();
            _session.Log.Info("Approvals", $"Approved: {name} ({kind}){(name != row.Original ? $", named as {row.Original}" : "")}" +
                                           $"{(row.FromImgflip ? ", from the imgflip list" : "")}");
            Show(Paragraphs(L10n.Format(Strings.Approvals_Approved, name, Kind(kind)), Requeued(queued)));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Approvals", $"Approving {row.Name} failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Allows a blocked term again (solution assistant step 1 undone): it counts as a new term for the targeted re-analysis.</summary>
    private async void Unblock_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || VocabularyPath is not { } path || (sender as FrameworkElement)?.DataContext is not BlockedRow { Term: var term })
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
            VocabularyFile.Unblock(path, [term]);
            var queued = await QueueAsync();
            _session.Log.Info("Approvals", $"Allowed again: {term}");
            Show(Paragraphs(L10n.Format(Strings.Approvals_Allowed, term), Requeued(queued)));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Warn("Approvals", $"Allowing {term} again failed: {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async void Decline_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || VocabularyPath is not { } path || (sender as FrameworkElement)?.DataContext is not NameRow row)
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

    private async void ApproveAll_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || VocabularyPath is not { } path || ImgflipList.ItemsSource is not List<NameRow> rows || rows.Count == 0)
        {
            return;
        }
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Approvals_AllTitle,
                L10n.Format(Strings.Approvals_AllQuestion, rows.Count), Strings.Dialog_ApproveAll))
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
            // one change of the (synced) file for all of them; an invalid edited name stops it before anything is written
            VocabularyFile.Approve(path, [.. rows.Select(r => (r.Name.Trim(), (string?)null))], NameKind.Template);
            var queued = await QueueAsync();
            _session.Log.Info("Approvals", $"imgflip: {rows.Count} templates approved: {string.Join(", ", rows.Select(r => r.Name.Trim()))}");
            Show(Paragraphs(L10n.Format(Strings.Approvals_AllDone, rows.Count), Requeued(queued)));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or ConfigException or System.Text.Json.JsonException)
        {
            ShowLine(ErrorText.Line(ex, Strings.Common_NotSaved));
            _session.Log.Error("Approvals", "Approving templates failed", ex);
        }
        finally
        {
            _busy = false;
        }
    }
}

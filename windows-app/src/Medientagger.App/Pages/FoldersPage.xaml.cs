using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

public partial class FoldersPage : UserControl, IPage
{
    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private IReadOnlyList<FolderNode>? _tree;
    private bool _summaryQueued;
    private bool _dirty;

    public FoldersPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        TextLink.Show(FormatsNote, Strings.Folders_FormatsNote, Strings.Common_ToSetting, "setup#formats", navigate, "FormatsNoteLink");
    }

    /// <summary>Sent here by the setup assistant: back to it after saving.</summary>
    private void BackToWizard_Click(object sender, RoutedEventArgs e) => _navigate("wizard");

    public async void OnShown()
    {
        WizardBox.Visibility = _session.WizardReturn == "folders" ? Visibility.Visible : Visibility.Collapsed;
        if (_tree is null)
        {
            await LoadFoldersAsync();
        }
    }

    /// <summary>A message in the critical box (no account, invalid settings, folders not readable); null hides it.</summary>
    private void ShowProblem(string? problem)
    {
        ProblemText.Text = problem ?? "";
        ProblemBox.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Reads the folders; <paramref name="keep"/>: ticks not saved yet that stay (reading again).</summary>
    private async Task LoadFoldersAsync(FolderSelectionResult? keep = null)
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            // nothing to choose from: only the reason
            ShowProblem(_session.Problem ?? Strings.Common_NoConfig);
            TreeCard.Visibility = Footer.Visibility = Visibility.Collapsed;
            return;
        }
        ShowProblem(null);
        SaveFoldersButton.IsEnabled = ReloadFoldersButton.IsEnabled = false;
        FolderSummary.Text = Strings.Folders_Reading;
        try
        {
            // Background thread: only directory listings. UI objects are touched after the await.
            var roots = await Task.Run(() =>
            {
                var online = new List<ScannedFile>();
                var all = MediaScanner.Scan(ctx.Account, ctx.Account.Folders.Select(f => f.Remote), [.. ctx.Locations.OwnFolders], null, online, files: ctx.Config.Files).ToList();
                return FolderTree.Build(ctx.Account, all, online);
            });
            var firstRun = ctx.Config.SelectedFolders.Count == 0 && ctx.Config.ExcludedFolders.Count == 0;
            if (keep is not null)
            {
                FolderTree.Apply(roots, keep.Selected, keep.Excluded);
            }
            else if (firstRun)
            {
                FolderTree.ApplyDefault(roots);
            }
            else
            {
                FolderTree.Apply(roots, ctx.Config.SelectedFolders, ctx.Config.ExcludedFolders);
            }
            FolderHint.Text = Strings.Folders_Suggestion;
            FolderHintBox.Visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
            foreach (var n in roots.SelectMany(r => r.SelfAndDescendants()))
            {
                n.PropertyChanged += (_, _) =>
                {
                    _dirty = true;
                    QueueSummary();
                };
            }
            _tree = roots;
            _dirty = firstRun || keep is not null;
            FolderTreeView.ItemsSource = roots;
            UpdateSummary();
            SaveFoldersButton.IsEnabled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ConfigException)
        {
            FolderSummary.Text = "";
            ShowProblem(Strings.Folders_ReadFailed);
            _session.Log.Error("Folders", "The folders could not be read", ex);
        }
        finally
        {
            ReloadFoldersButton.IsEnabled = true;
        }
    }

    // Toggling a folder changes many nodes at once; recompute the summary once afterwards.
    private void QueueSummary()
    {
        if (_summaryQueued)
        {
            return;
        }
        _summaryQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _summaryQueued = false;
            UpdateSummary();
        }, DispatcherPriority.Background);
    }

    private void UpdateSummary()
    {
        if (_tree is null)
        {
            return;
        }
        var s = FolderTree.ToSelection(_tree);
        // a kind with none is left out ("41 photos", not "41 photos, 0 videos"); nothing at all says "0 photos"
        var kinds = new List<string>();
        if (s.Images > 0 || s.Videos == 0)
        {
            kinds.Add(L10n.Plural(s.Images, Strings.Common_Images_One, Strings.Common_Images_Other));
        }
        if (s.Videos > 0)
        {
            kinds.Add(L10n.Plural(s.Videos, Strings.Common_Videos_One, Strings.Common_Videos_Other));
        }
        FolderSummary.Text = L10n.Format(Strings.Folders_Selected, string.Join(", ", kinds));
        OnlineHint.Text = s.Online > 0 ? L10n.Plural(s.Online, Strings.Folders_OnlineHint_One, Strings.Folders_OnlineHint_Other) : "";
        OnlineHintBox.Visibility = s.Online > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSaveButton();
        if (_dirty)
        {
            FolderStatus.Text = Strings.Folders_Unsaved; // the user's ticks or the suggestion of the first start
        }
        else if (string.IsNullOrEmpty(FolderStatus.Text))
        {
            // "applies on every PC" only when the settings lie in a Nextcloud folder (otherwise only this PC has them)
            var shared = _session.Context?.Account.FolderFor(_session.Locations.ConfigDir) is not null;
            FolderStatus.Text = shared ? Strings.Folders_SavedEverywhere : Strings.Folders_Saved;
        }
    }

    private async void ReloadFolders_Click(object sender, RoutedEventArgs e)
    {
        // the online hint sends the user here after fetching files to the PC: ticks not saved yet are kept
        var keep = _dirty && _tree is not null ? FolderTree.ToSelection(_tree) : null;
        _tree = null;
        FolderStatus.Text = "";
        await LoadFoldersAsync(keep);
    }

    /// <summary>"Save selection" leads while there is something to save; otherwise it only reads the files in again.</summary>
    private void ShowSaveButton()
    {
        if (_dirty)
        {
            SaveFoldersButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
        }
        else
        {
            SaveFoldersButton.ClearValue(StyleProperty);
        }
    }

    /// <summary>
    /// Space on the selected folder ticks or unticks it (keyboard): the check boxes are not focusable inside the tree -
    /// the tree item has the focus - so without this a keyboard user could move through the folders but not choose any.
    /// </summary>
    private void FolderTreeView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && FolderTreeView.SelectedItem is FolderNode node)
        {
            node.IsChecked = !node.IsChecked;
            e.Handled = true;
        }
    }

    private async void SaveFolders_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    /// <summary>"Save selection": writes the selection, reads the selected folders into the catalog and says what changed.</summary>
    internal async Task SaveAsync()
    {
        var ctx = _session.Context;
        if (ctx is null || _tree is null)
        {
            return;
        }
        // Not during a run: a run keeps the file list of its start and would go on
        // analysing and uploading a folder deselected meanwhile. The reservation also keeps the background from starting
        // a run while the selection is written and read in.
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Folders)));
        if (reservation is null)
        {
            FolderStatus.Text = _session.Runs.BusyText;
            return;
        }
        var sel = FolderTree.ToSelection(_tree);
        SaveFoldersButton.IsEnabled = false;
        FolderStatus.Text = Strings.Folders_Saving;
        try
        {
            ConfigFolders.Save(ctx.Locations.ConfigFile, sel.Selected, sel.Excluded);
            _session.Reload();
            var fresh = _session.Context!;
            var summary = await Task.Run(() =>
            {
                using var catalog = Catalog.Open(MedientaggerPaths.Database);
                var files = MediaScanner.Scan(fresh.Account, fresh.Config.SelectedFolders, [.. fresh.Locations.OwnFolders], fresh.Config.ExcludedFolders, files: fresh.Config.Files);
                return catalog.ApplyScan(files, fresh.Config.SelectedFolders, DateTimeOffset.UtcNow, fresh.Config.ExcludedFolders, fresh.Config.Files);
            });
            _dirty = false;
            ShowSaveButton();
            FolderHintBox.Visibility = Visibility.Collapsed;
            FolderStatus.Text = L10n.Format(Strings.Folders_SavedResult, L10n.Plural(summary.Seen, Strings.Common_Files_One, Strings.Common_Files_Other),
                summary.New, summary.Changed, summary.Missing);
            _session.Log.Info("Folders", $"Selection saved: {string.Join(", ", sel.Selected)} ({sel.Excluded.Count} exclusions); " +
                $"catalog {summary.Seen} files, {summary.New} new, {summary.Changed} changed, {summary.Missing} no longer present");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ConfigException or Microsoft.Data.Sqlite.SqliteException)
        {
            FolderStatus.Text = Strings.Common_NotSaved;
            _session.Log.Error("Folders", "Selection not saved", ex);
        }
        finally
        {
            SaveFoldersButton.IsEnabled = true;
        }
    }
}

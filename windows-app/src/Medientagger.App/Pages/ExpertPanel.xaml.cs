using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The expert mode: the app prescribes the measured
/// models; this switch, after a question, lets the user choose other local models that understand images. Saved in
/// config.json (every PC sharing the settings analyses alike). Other models are another pipeline: every file is analysed
/// again, and only a fresh sample releases the upload. Switching it off goes back to the prescribed models.
/// </summary>
public partial class ExpertPanel : UserControl
{
    private AppSession? _session;
    private bool _busy; // a save is under way (it awaits the catalog and a question)

    public ExpertPanel() => InitializeComponent();

    /// <summary>The models in effect changed (config.json saved and reloaded): the card shows them.</summary>
    public event Action? ModelsSaved;

    public void Show(AppSession session)
    {
        _session = session;
        var o = session.Context?.Config.Ollama;
        ExpertToggle.IsChecked = o?.ExpertMode == true;
        ExpertToggle.IsEnabled = o is not null;
        ModelsBox.Visibility = o?.ExpertMode == true ? Visibility.Visible : Visibility.Collapsed;
        ExpertStatus.Text = "";
        if (o is { ExpertMode: true })
        {
            _ = LoadModelsAsync(o);
        }
    }

    /// <summary>The saved models the lists were set to last.</summary>
    private (string Propose, string Verify)? _shownModels;

    /// <summary>Fills both lists: the installed models that understand images, and always the two in effect.</summary>
    internal async Task LoadModelsAsync(OllamaSettings o)
    {
        ExpertSaveButton.IsEnabled = false;
        IReadOnlyList<string> local = [];
        try
        {
            local = await _session!.ListVisionModels(o.Host, CancellationToken.None);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ExpertStatus.Text = Strings.Setup_ExpertNoOllama;
            _session!.Log.Warn("Settings", $"Expert mode: local models not read ({ex.Message})");
        }
        var models = local.Union([o.ProposeModel, o.VerifyModel], StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        // the same models installed and saved as shown last (the page shown again, Ollama started): a choice not saved yet stays
        var same = ProposeBox.ItemsSource is IEnumerable<string> old && old.SequenceEqual(models, StringComparer.Ordinal)
            && _shownModels == (o.ProposeModel, o.VerifyModel);
        if (!same)
        {
            ProposeBox.ItemsSource = models;
            VerifyBox.ItemsSource = models;
            ProposeBox.SelectedItem = o.ProposeModel;
            VerifyBox.SelectedItem = o.VerifyModel;
            _shownModels = (o.ProposeModel, o.VerifyModel);
        }
        ExpertSaveButton.IsEnabled = true;
    }

    // Checked/Unchecked rather than Click: a screen reader switches through UI Automation, which raises no Click. The
    // box set from the code (the page shown, a change taken back) matches the saved mode and asks nothing.
    private async void Expert_Changed(object sender, RoutedEventArgs e) => await SetExpertModeAsync(ExpertToggle.IsChecked == true);

    /// <summary>On: after a question, the mode only (the models stay the prescribed ones until chosen). Off: the prescribed models.</summary>
    private async Task SetExpertModeAsync(bool on)
    {
        if (_session?.Context is not { } ctx)
        {
            return;
        }
        var before = ctx.Config.Ollama;
        if (_busy)
        {
            ExpertToggle.IsChecked = before.ExpertMode; // one write at a time
            return;
        }
        if (on == before.ExpertMode)
        {
            return;
        }
        void Restore(string status)
        {
            ExpertToggle.IsChecked = before.ExpertMode;
            ExpertStatus.Text = status;
        }
        if (_session.RunActive)
        {
            Restore(Strings.Settings_NotWhileRunning);
            return;
        }
        var owner = Window.GetWindow(this);
        var asked = on
            ? AppDialog.Confirm(owner, DialogTone.Warning, Strings.Setup_ExpertOnTitle, Strings.Setup_ExpertOnQuestion, Strings.Dialog_ExpertOn)
            : before.UsesStandardModels // nothing changes for the analysis: no question
              || AppDialog.Confirm(owner, DialogTone.Question, Strings.Setup_ExpertOffTitle,
                  L10n.Format(Strings.Setup_ExpertOffQuestion, OllamaSettings.Default.ProposeModel, OllamaSettings.Default.VerifyModel), Strings.Dialog_ExpertOff);
        if (!asked)
        {
            Restore(Strings.Settings_NothingChanged);
            return;
        }
        var after = before.WithModels(on, before.ProposeModel, before.VerifyModel);
        if (!Save(after, on ? $"Expert mode on (models unchanged: {after.ProposeModel}, {after.VerifyModel})"
                            : $"Expert mode off: the prescribed models again ({after.ProposeModel}, {after.VerifyModel})", Restore))
        {
            return;
        }
        ModelsBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ExpertStatus.Text = on ? Strings.Setup_ExpertOnSaved : Strings.Setup_ExpertOffSaved;
        if (on)
        {
            // Ollama not answering shows its own line instead
            ExpertStatus.Text = "";
            await LoadModelsAsync(after);
            ExpertStatus.Text = ExpertStatus.Text.Length == 0 ? Strings.Setup_ExpertOnSaved : ExpertStatus.Text;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveModelsAsync();

    /// <summary>The chosen models, after a question: every analysed file is analysed again, a fresh sample releases them.</summary>
    internal async Task SaveModelsAsync()
    {
        if (_busy || _session?.Context is not { } ctx || ProposeBox.SelectedItem is not string propose || VerifyBox.SelectedItem is not string verify)
        {
            return;
        }
        _busy = true;
        ExpertSaveButton.IsEnabled = false;
        ExpertToggle.IsEnabled = false;
        try
        {
            await SaveModelsAsync(ctx, propose, verify);
        }
        finally
        {
            _busy = false;
            ExpertSaveButton.IsEnabled = true;
            ExpertToggle.IsEnabled = true;
        }
    }

    private async Task SaveModelsAsync(AppContextInfo ctx, string propose, string verify)
    {
        var before = ctx.Config.Ollama;
        OllamaSettings after;
        try
        {
            after = before.WithModels(true, propose, verify);
        }
        catch (ConfigException)
        {
            ExpertStatus.Text = Strings.Common_NotSaved; // never offered (cloud, odd name) - defence only
            return;
        }
        if (after == before)
        {
            ExpertStatus.Text = Strings.Settings_NothingChanged;
            return;
        }
        var session = _session!;
        if (session.RunActive)
        {
            ExpertStatus.Text = Strings.Settings_NotWhileRunning;
            return;
        }
        // the files analysed with other models than the chosen ones (a digest not read yet: see ModelIdentity.VersionSuffix)
        var target = ctx.PipelineVersionWith(ctx.Config.Analysis, ModelIdentity.From(after, ctx.ModelDigests));
        int analysed;
        try
        {
            analysed = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return c.AnalysedWithOtherPipeline(target);
            });
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            ExpertStatus.Text = Strings.Common_NotSaved;
            session.Log.Error("Settings", "Expert mode: catalog not readable", ex);
            return;
        }
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning, Strings.Setup_ExpertModelsTitle,
                L10n.Format(Strings.Setup_ExpertModelsQuestion, propose, verify,
                    L10n.Plural(analysed, Strings.Common_Files_One, Strings.Common_Files_Other)), Strings.Dialog_ChangeModels))
        {
            ExpertStatus.Text = Strings.Settings_NothingChanged;
            return;
        }
        if (Save(after, $"Models chosen in the expert mode: {before.ProposeModel} -> {propose}, {before.VerifyModel} -> {verify} " +
                        $"({analysed} analysed files will be analysed again; a fresh sample releases them)", s => ExpertStatus.Text = s))
        {
            ExpertStatus.Text = L10n.Format(Strings.Setup_ExpertModelsSaved, propose, verify);
        }
    }

    /// <summary>Saves the Ollama settings (taken after the question: the background may have started a run).</summary>
    private bool Save(OllamaSettings after, string logLine, Action<string> failed)
    {
        var session = _session!;
        using var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings)));
        if (reservation is null)
        {
            failed(session.Runs.BusyText);
            return false;
        }
        try
        {
            OllamaSettings.Save(session.Context!.Locations.ConfigFile, after);
            session.Log.Info("Settings", logLine);
            session.Reload();
            ModelsSaved?.Invoke();
            return true;
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            failed(ErrorText.Line(ex, Strings.Common_NotSaved));
            session.Log.Error("Settings", "Expert mode not saved", ex);
            return false;
        }
    }
}

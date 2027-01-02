using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Window language and tag language (setup card "Sprache" and step 1 of the setup assistant). A different window
/// language rebuilds the window at once; a different tag language asks first when files were analysed already.
/// </summary>
public partial class LanguagePanel : UserControl
{
    /// <summary>The choices of the language box: "auto" first, then the fixed languages (named in their own language, like Nextcloud).</summary>
    private static readonly string[] LanguageChoices = [L10n.Auto, .. L10n.Languages];

    private AppSession? _session;
    private bool _loading;

    /// <summary>The tag languages offered: built-in prompts and a vocabulary file in the settings folder.</summary>
    private List<string> _tagLanguages = [];

    public LanguagePanel() => InitializeComponent();

    /// <summary>The tag language was changed and saved (config.json reloaded).</summary>
    public event Action? TagLanguageSaved;

    public void Show(AppSession session)
    {
        _session = session;
        _loading = true;
        try
        {
            ShowLanguage();
            ShowTagLanguage();
        }
        finally
        {
            _loading = false;
        }
    }

    private static string LanguageName(string code) => L10n.NameOf(code);

    private void ShowLanguage()
    {
        var account = L10n.FromNextcloud(_session!.Settings.AccountLanguage);
        ComboEntries.Set(LanguageBox, [.. LanguageChoices.Select(c => c == L10n.Auto
            ? L10n.Format(Strings.Setup_LanguageAuto, account is null ? Strings.Setup_LanguageAutoUnknown : LanguageName(account))
            : LanguageName(c))]);
        var index = Array.IndexOf(LanguageChoices, _session.Settings.Language);
        LanguageBox.SelectedIndex = index < 0 ? 0 : index;
        LanguageStatus.Text = Strings.Setup_LanguageHint;
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _session is null || LanguageBox.SelectedIndex < 0)
        {
            return;
        }
        var choice = LanguageChoices[LanguageBox.SelectedIndex];
        if (choice == _session.Settings.Language)
        {
            return;
        }
        if (_session.Runs.Reserved is { } busy)
        {
            // an upload, the removal or a model download shows its progress on its page: rebuilding the window would hide it
            LanguageStatus.Text = L10n.Format(Strings.Setup_LanguageBusy, busy.Ui);
            _loading = true;
            ShowLanguage();
            _loading = false;
            return;
        }
        try
        {
            _session.SetLanguage(choice); // a different language rebuilds the window (this page included)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LanguageStatus.Text = Strings.Common_NotSaved;
            _session.Log.Error("Setup", "Language setting not saved", ex);
        }
    }

    private void ShowTagLanguage()
    {
        var ctx = _session!.Context;
        _tagLanguages = ctx is null ? []
            : [.. Vocabulary.Languages.Where(l => l == ctx.Config.Analysis.TagLanguage || File.Exists(ctx.Locations.VocabularyFileFor(l)))];
        ComboEntries.Set(TagLanguageBox, [.. _tagLanguages.Select(l => ModelPrompts.For(l).Name)]);
        TagLanguageBox.SelectedIndex = ctx is null ? -1 : _tagLanguages.IndexOf(ctx.Config.Analysis.TagLanguage);
        TagLanguageBox.IsEnabled = ctx is not null;
        // the line under the box keeps the result of the last change (the hint stands there from the XAML until then):
        // pages show the panel again (a link to the open page, another view), the setup assistant also after every saved
        // tag language and once Ollama has started
    }

    private async void TagLanguage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagLanguageBox.SelectedIndex < 0)
        {
            return;
        }
        await ChangeTagLanguageAsync(_tagLanguages[TagLanguageBox.SelectedIndex]);
    }

    /// <summary>
    /// Another tag language (any time, with a warning): the files analysed in another language are analysed again (the
    /// pipeline version differs), the sample must be reviewed again before anything is uploaded, then the upload replaces
    /// our own AI tags; manual tags are never touched. Back to the language the files are analysed in: nothing is
    /// analysed again, so nothing is asked.
    /// </summary>
    internal async Task ChangeTagLanguageAsync(string choice)
    {
        if (_session is null || _session.Context is not { } ctx)
        {
            return;
        }
        var before = ctx.Config.Analysis;
        if (choice == before.TagLanguage)
        {
            return;
        }
        void Restore(string status)
        {
            _loading = true;
            ShowTagLanguage();
            _loading = false;
            TagLanguageStatus.Text = status;
        }
        if (_session.RunActive)
        {
            Restore(Strings.Settings_NotWhileRunning);
            return;
        }
        if (_session.Runs.Reserved is { } busy)
        {
            Restore(L10n.Format(Strings.Setup_LanguageBusy, busy.Ui));
            return;
        }
        try
        {
            var target = ctx.PipelineVersionWith(before with { TagLanguage = choice });
            var (analysed, again) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return (c.CountByStatus().GetValueOrDefault(FileStatus.Done), c.AnalysedWithOtherPipeline(target));
            });
            var name = ModelPrompts.For(choice).Name;
            if (again > 0 && !AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning, Strings.Setup_TagLanguageTitle,
                    L10n.Format(again == 1 ? Strings.Setup_TagLanguageConfirm_One : Strings.Setup_TagLanguageConfirm_Other, name, again),
                    Strings.Dialog_ChangeLanguage))
            {
                Restore(Strings.Settings_NothingChanged);
                return;
            }
            // Taken after the question - the background may have started a run while it was open
            using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings)));
            if (reservation is null)
            {
                Restore(_session.Runs.BusyText);
                return;
            }
            AnalysisSettings.Save(ctx.Locations.ConfigFile, before with { TagLanguage = choice });
            _session.Log.Info("Settings", $"Tag language: {before.TagLanguage} -> {choice} ({again} analysed files will be analysed again)");
            _session.Reload();
            Restore(L10n.Format(again == 0 && analysed > 0 ? Strings.Setup_TagLanguageSavedAnalysed : Strings.Setup_TagLanguageSaved, name));
            TagLanguageSaved?.Invoke();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException)
        {
            Restore(Strings.Common_NotSaved);
            _session.Log.Error("Settings", "Tag language not saved", ex);
        }
    }
}

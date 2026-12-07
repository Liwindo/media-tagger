using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Strictness and switched-off areas (solution assistant steps 2 + 3, and the setup card "Analyse"). Saving writes
/// config.json (comments stay), reloads the session and applies the change at once: tags of switched-off areas are
/// dropped; another strictness re-analyses the analysed files with the next start.
/// </summary>
public partial class AnalysisSettingsPanel : UserControl
{
    private readonly Dictionary<Strictness, RadioButton> _strictness = [];
    private readonly Dictionary<AnalysisArea, CheckBox> _areas = [];
    private AppSession? _session;
    private bool _busy;

    public AnalysisSettingsPanel()
    {
        InitializeComponent();
        foreach (var s in Enum.GetValues<Strictness>())
        {
            // The name, its description below in the caption style (one line each instead of one long line)
            var rb = new RadioButton
            {
                GroupName = "strictness-" + GetHashCode(),
                Margin = new Thickness(0, 2, 0, 2),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = AnalysisLabels.Name(s), Style = (Style)FindResource("Body") },
                        new TextBlock { Text = AnalysisLabels.Description(s), Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 4, 0, 0) },
                    },
                },
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(rb, "Strictness" + s);
            System.Windows.Automation.AutomationProperties.SetName(rb, AnalysisLabels.Name(s));
            _strictness[s] = rb;
            StrictnessPanel.Children.Add(rb);
        }
        foreach (var a in Enum.GetValues<AnalysisArea>())
        {
            var cb = new CheckBox { Margin = new Thickness(0, 2, 0, 2) };
            System.Windows.Automation.AutomationProperties.SetAutomationId(cb, "Area" + a);
            _areas[a] = cb;
            AreaPanel.Children.Add(cb);
        }
    }

    /// <summary>Saved: the session was reloaded; the text says what happens next.</summary>
    public event Action<string>? Saved;

    /// <summary>Shows the settings in effect; <paramref name="wrongByArea"/> adds how many wrong tags each area caused.</summary>
    public void Show(AppSession session, IReadOnlyDictionary<AnalysisArea, int>? wrongByArea = null)
    {
        _session = session;
        var a = session.Context?.Config.Analysis ?? AnalysisSettings.Default;
        foreach (var (s, rb) in _strictness)
        {
            rb.IsChecked = s == a.Strictness;
        }
        foreach (var (area, cb) in _areas)
        {
            cb.IsChecked = !a.DisabledAreas.Contains(area);
            var wrong = wrongByArea?.GetValueOrDefault(area) ?? 0;
            cb.Content = wrong > 0 ? L10n.Format(Strings.Settings_WrongMarked, AnalysisLabels.Name(area), wrong) : AnalysisLabels.Name(area);
            System.Windows.Automation.AutomationProperties.SetName(cb, AnalysisLabels.Brief(area));
        }
        IsEnabled = session.Context is not null;
    }

    /// <summary>The chosen strictness and areas; everything else of the analysis settings (the tag language) stays.</summary>
    private AnalysisSettings SelectedFrom(AnalysisSettings current) => current with
    {
        Strictness = _strictness.First(kv => kv.Value.IsChecked == true).Key,
        DisabledAreas = _areas.Where(kv => kv.Value.IsChecked != true).Select(kv => kv.Key).ToHashSet(),
    };

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    internal async Task SaveAsync()
    {
        if (_busy || _session?.Context is not { } ctx)
        {
            return;
        }
        if (_session.RunActive)
        {
            Info.Text = Strings.Settings_NotWhileRunning;
            return;
        }
        var before = ctx.Config.Analysis;
        var after = SelectedFrom(before);
        if (after.Equals(before))
        {
            Info.Text = Strings.Settings_NoChange;
            return;
        }
        _busy = true;
        SaveButton.IsEnabled = false;
        try
        {
            // only the files analysed with another strictness: back to an earlier one keeps the analyses made with it
            var target = TagPipeline.VersionFor(after.TagLanguage, after.Strictness, ctx.Models);
            var (analysed, again) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return (c.CountByStatus().GetValueOrDefault(FileStatus.Done), c.AnalysedWithOtherPipeline(target));
            });
            var off = after.DisabledAreas.Except(before.DisabledAreas).ToList();
            var on = before.DisabledAreas.Except(after.DisabledAreas).ToList();
            var strictness = after.Strictness != before.Strictness;
            var lines = new List<string>();
            if (strictness && again > 0)
            {
                lines.Add(L10n.Format(again == 1 ? Strings.Settings_StrictnessChange_One : Strings.Settings_StrictnessChange_Other,
                    AnalysisLabels.Name(after.Strictness), again));
            }
            if (off.Count > 0)
            {
                lines.Add(L10n.Format(Strings.Settings_SwitchOff, string.Join(", ", off.Select(AnalysisLabels.Brief))));
            }
            if (on.Count > 0)
            {
                lines.Add(L10n.Format(Strings.Settings_SwitchOn, string.Join(", ", on.Select(AnalysisLabels.Brief))));
            }
            if (lines.Count > 0 && !AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Settings_ChangeTitle, string.Join("\n\n", lines),
                    Strings.Dialog_Change))
            {
                Show(_session);
                Info.Text = Strings.Settings_NothingChanged;
                return;
            }
            // Taken after the question - the background may have started a run while it was open; held
            // until the term list is re-applied (a run started in between would analyse with the old settings)
            using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings)));
            if (reservation is null)
            {
                Show(_session);
                Info.Text = _session.Runs.BusyText;
                return;
            }
            AnalysisSettings.Save(ctx.Locations.ConfigFile, after);
            _session.Log.Info("Settings", $"Analysis: strictness {AnalysisLabels.English(after.Strictness)}, switched off: " +
                (after.DisabledAreas.Count == 0 ? "nothing" : string.Join(", ", after.DisabledAreas.Order().Select(AnalysisLabels.English))));
            _session.Reload();
            if (_session.Context is { } now)
            {
                var pipe = now.CreatePipeline();
                var log = _session.Log;
                await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log);
                });
            }
            var next = (strictness && (again > 0 || analysed == 0)) || on.Count > 0 ? Strings.Settings_SavedReanalyse
                : off.Count > 0 ? Strings.Settings_SavedRemoved
                : Strings.Settings_SavedAnalysed;
            Info.Text = next;
            Saved?.Invoke(next);
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Info.Text = Strings.Common_NotSaved; // the details are in the log
            _session.Log.Error("Settings", "Analysis settings not saved", ex);
        }
        finally
        {
            _busy = false;
            SaveButton.IsEnabled = true;
        }
    }
}

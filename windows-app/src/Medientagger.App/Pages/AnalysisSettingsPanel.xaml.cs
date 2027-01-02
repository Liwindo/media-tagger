using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Strictness, switched-off areas and names on every image type (solution assistant steps 2 + 3, and the setup card
/// "Analyse"). Saving writes config.json (comments stay), reloads the session and applies the change at once: tags of
/// switched-off areas are dropped; another strictness or a change of the name rule re-analyses the analysed files with
/// the next start (the question says how many and about how long).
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
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = AnalysisLabels.Name(s), Style = (Style)FindResource("Body") },
                        new TextBlock { Text = AnalysisLabels.Description(s), Style = (Style)FindResource("OptionHint") },
                    },
                },
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(rb, "Strictness" + s);
            System.Windows.Automation.AutomationProperties.SetName(rb, AnalysisLabels.Name(s));
            _strictness[s] = rb;
            StrictnessPanel.Children.Add(Spacing.ApplyInList(rb, StrictnessPanel.Children.Count, Spacing.Option));
        }
        foreach (var a in Enum.GetValues<AnalysisArea>())
        {
            var cb = Spacing.ApplyInList(new CheckBox(), AreaPanel.Children.Count, Spacing.Option);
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
        NamesBox.IsChecked = a.NamesOnAllTypes;
        IsEnabled = session.Context is not null;
    }

    /// <summary>The chosen strictness, areas and name rule; everything else of the analysis settings (the tag language) stays.</summary>
    private AnalysisSettings SelectedFrom(AnalysisSettings current) => current with
    {
        Strictness = _strictness.First(kv => kv.Value.IsChecked == true).Key,
        DisabledAreas = _areas.Where(kv => kv.Value.IsChecked != true).Select(kv => kv.Key).ToHashSet(),
        NamesOnAllTypes = NamesBox.IsChecked == true,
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
            var target = ctx.PipelineVersionWith(after);
            var (analysed, again, time) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return (c.CountByStatus().GetValueOrDefault(FileStatus.Done), c.AnalysedWithOtherPipeline(target), c.AnalysisTime());
            });
            var off = after.DisabledAreas.Except(before.DisabledAreas).ToList();
            var on = before.DisabledAreas.Except(after.DisabledAreas).ToList();
            var strictness = after.Strictness != before.Strictness;
            var names = after.NamesOnAllTypes != before.NamesOnAllTypes;
            var lines = new List<string>();
            if (strictness && again > 0)
            {
                lines.Add(L10n.Format(again == 1 ? Strings.Settings_StrictnessChange_One : Strings.Settings_StrictnessChange_Other,
                    AnalysisLabels.Name(after.Strictness), again));
            }
            if (names && again > 0)
            {
                // how long: the measured time per file (none measured yet: no estimate)
                var duration = RunEstimate.Remaining(again, time.AverageMs) is { } t ? $" ({RunEstimate.Text(t)})" : "";
                lines.Add(L10n.Format(again == 1 ? Strings.Settings_NamesChange_One : Strings.Settings_NamesChange_Other,
                    after.NamesOnAllTypes ? Strings.Settings_SwitchedOn : Strings.Settings_SwitchedOff, again, duration));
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
                (after.DisabledAreas.Count == 0 ? "nothing" : string.Join(", ", after.DisabledAreas.Order().Select(AnalysisLabels.English))) +
                $", names on every image type: {(after.NamesOnAllTypes ? "on" : "off")}");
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
            if (off.Count > 0)
            {
                _session.Background.CompareSoon(); // the areas' tags come off the server with the next run, also in the background
            }
            var next = ((strictness || names) && (again > 0 || analysed == 0)) || on.Count > 0 ? Strings.Settings_SavedReanalyse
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

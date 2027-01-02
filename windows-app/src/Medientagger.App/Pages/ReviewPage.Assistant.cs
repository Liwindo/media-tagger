using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The solution assistant in the review view (see <see cref="SolutionAssistant"/>): shown instead
/// of the file view when the current sample is fully reviewed and its error rate is not below the chosen limit.
/// </summary>
public partial class ReviewPage
{
    private readonly Dictionary<string, CheckBox> _blockBoxes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _keepTerms = new(StringComparer.Ordinal); // unticked by the user
    private int _round;
    private int _autoOpenedRound; // the assistant opens by itself once per round
    private bool _assistantWired;

    private void ShowAssistant(ReleaseState release, ReviewStats s)
    {
        if (!_assistantWired)
        {
            _assistantWired = true;
            AssistantSettings.Saved += async msg =>
            {
                ShowResultInfo(msg);
                await LoadAsync();
            };
            AssistantLimit.Saved += async msg =>
            {
                ShowResultInfo(msg);
                await LoadAsync();
            };
        }
        var needed = SolutionAssistant.IsNeeded(release);
        AssistantToggle.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        if (!needed)
        {
            SetAssistantOpen(false);
            return;
        }
        if (_autoOpenedRound != _round)
        {
            _autoOpenedRound = _round;
            SetAssistantOpen(true);
        }
        var rate = s.ErrorRate ?? 0;
        AssistantTitle.Text = L10n.Format(Strings.Assistant_Title, _session.Rate(rate), s.Limit.Text());

        // step 1: the terms marked wrong (ticked unless the user unticked them)
        var candidates = _vocab is null ? [] : SolutionAssistant.BlockCandidates(s, _vocab);
        BlockPanel.Children.Clear();
        _blockBoxes.Clear();
        foreach (var t in candidates)
        {
            var cb = new CheckBox
            {
                Content = L10n.Format(Strings.Assistant_TermWrong, t.Tag, t.Wrong, t.Total),
                IsChecked = !_keepTerms.Contains(t.Tag),
            };
            Spacing.Apply(cb, Spacing.FlowItem);
            System.Windows.Automation.AutomationProperties.SetName(cb, L10n.Format(Strings.Assistant_BlockName, t.Tag));
            var term = t.Tag;
            cb.Checked += (_, _) => _keepTerms.Remove(term);
            cb.Unchecked += (_, _) => _keepTerms.Add(term);
            _blockBoxes[term] = cb;
            BlockPanel.Children.Add(cb);
        }
        BlockNone.Visibility = candidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BlockButton.IsEnabled = candidates.Count > 0;

        // steps 2 + 3: strictness and areas (how many wrong tags each area caused)
        AssistantSettings.Show(_session, _vocab is null ? null : SolutionAssistant.WrongByArea(s, _vocab));

        // step 4: raise the limit - pre-filled with the smallest limit this sample passes;
        // three short paragraphs: the offer, what was measured, what the limit would be
        var every = rate > 0 ? L10n.Format(Strings.Assistant_EveryNth, Math.Round(1 / rate)) : "";
        RaiseText.Text = L10n.Format(Strings.Assistant_RaiseText, s.Wrong, s.Tags, _session.Rate(rate), every);
        if (SolutionAssistant.RaiseSuggestion(s) is { } raise)
        {
            RaiseIntro.Visibility = Visibility.Visible;
            TextLink.Show(RaiseLimit, L10n.Format(Strings.Assistant_RaiseLimit, raise.Text()), Strings.Common_ToSetting, "setup#analysis", _navigate, "RaiseLimitLink");
            AssistantLimit.Visibility = Visibility.Visible;
            AssistantLimit.Show(_session, raise);
        }
        else
        {
            RaiseIntro.Visibility = Visibility.Collapsed;
            RaiseLimit.Text = L10n.Format(Strings.Assistant_RaiseTooHigh, ErrorLimit.Maximum.Text());
            AssistantLimit.Visibility = Visibility.Collapsed;
        }
    }

    private void SetAssistantOpen(bool open)
    {
        var wasOpen = AssistantArea.Visibility == Visibility.Visible;
        AssistantArea.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        MainArea.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        AssistantToggle.Content = open ? Strings.Review_ToReview : Strings.Review_Assistant;
        if (wasOpen && !open)
        {
            Focus(); // keys mark tags again (only when coming back - never steal the focus from the input field)
        }
    }

    private void AssistantToggle_Click(object sender, RoutedEventArgs e) => SetAssistantOpen(AssistantArea.Visibility != Visibility.Visible);

    /// <summary>
    /// "assistant": the analysis page's "Open solution assistant" and the overview's next step lead to it; it opens by
    /// itself only once per round, so without this they would show the file view after it was closed once.
    /// If the round needs no assistant, loading the page closes it again (<see cref="ShowAssistant"/>).
    /// </summary>
    /// "untagged": the overview's link to the files without a tag - the option "all analysed files" with that filter
    /// (only in the view "Alle Funktionen", which has the option).
    public void ShowSection(string section)
    {
        if (section == "assistant")
        {
            ModeSample.IsChecked = true; // the assistant belongs to the sample (option "all analysed files")
            SetAssistantOpen(true);
        }
        else if (section == "untagged" && _session.View != AppView.Simple)
        {
            _wantWithoutTags = true; // taken by the next filling of the filters
            if (ModeAll.IsChecked == true)
            {
                if (!_loading && _allRows.Count > 0)
                {
                    FillFilters();
                    ShowAllRows(Current?.File.Id);
                }
            }
            else
            {
                ModeAll.IsChecked = true; // Mode_Changed loads the option, its filling of the filters takes the wish
            }
        }
    }

    private void ShowAssistantInfo(string text)
    {
        AssistantInfo.Text = text;
        AssistantInfo.Visibility = Visibility.Visible;
    }

    /// <summary>Step 1: blocks the ticked terms and draws a fresh sample (measured on this one the rate would flatter).</summary>
    private async void Block_Click(object sender, RoutedEventArgs e)
    {
        if (_session.Context is not { } ctx)
        {
            return;
        }
        if (_session.RunActive)
        {
            ShowAssistantInfo(Strings.Settings_NotWhileRunning);
            return;
        }
        var terms = _blockBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        if (terms.Count == 0)
        {
            ShowAssistantInfo(Strings.Assistant_NoneSelected);
            return;
        }
        var sample = ctx.Config.Sample;
        var size = sample.Memes + sample.Photos + sample.Videos;
        if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Assistant_BlockTitle,
                L10n.Format(Strings.Assistant_BlockQuestion, string.Join(", ", terms), size), Strings.Dialog_Block))
        {
            return;
        }
        // Taken after the question - the background may have started a run while it was open
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Block)));
        if (reservation is null)
        {
            ShowAssistantInfo(_session.Runs.BusyText);
            return;
        }
        BlockButton.IsEnabled = false;
        try
        {
            var log = _session.Log;
            var result = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                ctx.ScanSelection(c, DateTimeOffset.UtcNow); // the fresh sample comes from the current selection
                return SolutionAssistant.BlockAndResample(c, ctx.VocabularyFile, ctx.CreatePipeline, sample, terms, DateTimeOffset.UtcNow, log, FileSelection.FilterFor(c, ctx.Config).Allows);
            });
            _keepTerms.Clear();
            _session.Background.CompareSoon(); // their tags come off the server with the next run, also in the background
            var text = L10n.Format(Strings.Assistant_Blocked, string.Join(", ", result.Blocked)) + " " + (result.SampleFiles > 0
                ? L10n.Format(Strings.Assistant_BlockedNewSample, result.Round, L10n.Plural(result.SampleFiles, Strings.Common_Files_One, Strings.Common_Files_Other))
                : Strings.Assistant_BlockedNoSample);
            await LoadAsync();
            if (_rows.Count == 0)
            {
                EmptyText.Text = text + "\n\n" + EmptyText.Text;
            }
            else
            {
                ShowResultInfo(text);
            }
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            ShowAssistantInfo(Strings.Assistant_BlockFailed); // the details are in the log
            _session.Log.Error("Assistant", "Blocking failed", ex);
        }
        finally
        {
            BlockButton.IsEnabled = true;
        }
    }
}

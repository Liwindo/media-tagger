using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The acceptable error rate of the reviewed sample (a free number from 0.5 to 20 % with one
/// decimal place, default 2 %; set in the setup card "Analyse", the setup assistant and the solution assistant, where
/// "Grenze anheben" replaces "Trotzdem starten"). Saving writes config.json (comments stay) and reloads the session. A
/// question comes only when the change releases or locks the reviewed sample (default answer: No); refused while a run
/// is going (the run keeps the limit it started with). Nothing is analysed again.
/// </summary>
public partial class ErrorLimitPanel : UserControl
{
    private AppSession? _session;
    private bool _busy;

    public ErrorLimitPanel() => InitializeComponent();

    /// <summary>Saved: the session was reloaded; the text says what the new limit means for the sample.</summary>
    public event Action<string>? Saved;

    /// <summary>The value this panel put into the field last (null: none yet, or a reset asked for).</summary>
    private string? _shown;

    /// <summary>
    /// Shows the limit in effect, or <paramref name="suggestion"/> (the solution assistant's "raise to"). Shown again while
    /// the limit in effect is still the one shown, a value the user typed and did not save stays (the page reloads also
    /// without the user's doing).
    /// </summary>
    public void Show(AppSession session, ErrorLimit? suggestion = null)
    {
        _session = session;
        var text = (suggestion ?? session.ErrorLimit).Number();
        if (suggestion is not null || _shown != text || Value.Text == _shown)
        {
            Value.Text = text;
            _shown = text;
        }
        IsEnabled = session.Context is not null;
    }

    /// <summary>The limit in effect, also over a typed value (after "No", a refusal or a save).</summary>
    private void ShowSaved()
    {
        _shown = null;
        Show(_session!);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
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
        if (ErrorLimit.Parse(Value.Text) is not { } to)
        {
            Info.Text = Strings.ErrorLimit_Invalid;
            return;
        }
        var current = ctx.Config.Analysis;
        var from = current.ErrorLimit;
        if (to == from)
        {
            Info.Text = Strings.Settings_NoChange;
            return;
        }
        _busy = true;
        SaveButton.IsEnabled = false;
        try
        {
            var change = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return ErrorLimitChange.Preview(c, from, to);
            });
            if (change.After.Stats.ErrorRate is { } rate && (change.Releases || change.Locks))
            {
                var measured = ReviewStats.FormatRate(rate, precise: true, to);
                var question = change.Releases
                    ? L10n.Format(Strings.ErrorLimit_RaiseQuestion, measured, change.After.Stats.Wrong, change.After.Stats.Tags, to.Text(),
                        rate > 0 ? Math.Round(1 / rate) : 0)
                    : L10n.Format(Strings.ErrorLimit_LowerQuestion, measured, to.Text());
                if (!AppDialog.Confirm(Window.GetWindow(this), DialogTone.Warning,
                        change.Releases ? Strings.ErrorLimit_RaiseTitle : Strings.ErrorLimit_LowerTitle, question,
                        change.Releases ? Strings.Dialog_RaiseLimit : Strings.Dialog_LowerLimit))
                {
                    ShowSaved();
                    Info.Text = Strings.Settings_NothingChanged;
                    return;
                }
            }
            // Taken after the question - the background may have started a run while it was open
            using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings)));
            if (reservation is null)
            {
                ShowSaved();
                Info.Text = _session.Runs.BusyText;
                return;
            }
            change.Save(ctx.Locations.ConfigFile, current, _session.Log);
            _session.Reload();
            ShowSaved();
            var next = change.Releases ? L10n.Format(Strings.ErrorLimit_SavedReleased, to.Text())
                : change.Locks ? L10n.Format(Strings.ErrorLimit_SavedLocked, to.Text())
                : L10n.Format(Strings.ErrorLimit_Saved, to.Text());
            Info.Text = next;
            Saved?.Invoke(next);
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Info.Text = Strings.Common_NotSaved; // the details are in the log
            _session.Log.Error("Settings", "Acceptable error rate not saved", ex);
        }
        finally
        {
            _busy = false;
            SaveButton.IsEnabled = true;
        }
    }
}

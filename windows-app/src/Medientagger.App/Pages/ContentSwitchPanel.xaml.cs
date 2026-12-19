using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>What a switch of <see cref="ContentSwitchPanel"/> turns on or off.</summary>
public enum ContentKind
{
    Descriptions,
    ImageTexts,
}

/// <summary>
/// Descriptions and image texts on or off (setup card "Analyse"). A click applies at once and writes only this value of
/// config.json. Turning one off while this app has some of them on the server asks: remove them at the next
/// synchronisation (<see cref="ContentSwitch.Remove"/>), leave them (<see cref="ContentSwitch.Off"/>) or cancel. Turning
/// one on lets the next run compare the analysed files with the server again, so the existing ones go up. Under the
/// descriptions, while they are on, "Eigene Beschreibungen" (<see cref="ChangeOwnAsync"/>).
/// </summary>
public partial class ContentSwitchPanel : UserControl
{
    private AppSession? _session;
    private bool _busy;
    private bool _loading;

    public ContentSwitchPanel() => InitializeComponent();

    /// <summary>Shows the switches in effect.</summary>
    public void Show(AppSession session)
    {
        _session = session;
        var a = session.Context?.Config.Analysis ?? AnalysisSettings.Default;
        _loading = true; // setting the boxes is no change by the user
        try
        {
            DescriptionsBox.IsChecked = a.Descriptions == ContentSwitch.On;
            OwnBox.IsChecked = a.OwnDescriptions;
            OwnBox.Visibility = a.Descriptions == ContentSwitch.On ? Visibility.Visible : Visibility.Collapsed;
            TextsBox.IsChecked = a.ImageTexts == ContentSwitch.On;
        }
        finally
        {
            _loading = false;
        }
        IsEnabled = session.Context is not null;
    }

    /// <summary>A change is being asked about or saved.</summary>
    internal bool Busy => _busy;

    internal static string KindName(ContentKind kind) => kind == ContentKind.Descriptions ? Strings.Settings_Descriptions : Strings.Settings_ImageTexts;

    // Checked/Unchecked rather than Click: a toggle through UI Automation (screen readers) raises no Click
    private async void Switch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }
        var kind = sender == DescriptionsBox ? ContentKind.Descriptions : ContentKind.ImageTexts;
        await ChangeAsync(kind, ((CheckBox)sender).IsChecked == true);
    }

    /// <summary>Turns <paramref name="kind"/> on or off (asks first when turning off with some on the server).</summary>
    internal async Task ChangeAsync(ContentKind kind, bool on)
    {
        if (_busy || _session?.Context is not { } ctx)
        {
            return;
        }
        var session = _session;
        if (session.RunActive)
        {
            Show(session);
            Say(Strings.Settings_NotWhileRunning);
            return;
        }
        var before = ctx.Config.Analysis;
        var current = kind == ContentKind.Descriptions ? before.Descriptions : before.ImageTexts;
        _busy = true;
        try
        {
            ContentSwitch target;
            var onServer = 0;
            if (on)
            {
                target = ContentSwitch.On;
            }
            else
            {
                onServer = await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    return kind == ContentKind.Descriptions ? AiTagRemoval.CountDescriptions(c) : AiTagRemoval.Count(c).Texts; // per server file
                });
                target = ContentSwitch.Off;
                if (onServer > 0)
                {
                    var amount = kind == ContentKind.Descriptions
                        ? L10n.Plural(onServer, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other)
                        : L10n.Plural(onServer, Strings.Common_ImageTexts_One, Strings.Common_ImageTexts_Other);
                    var answer = AppDialog.Show(Window.GetWindow(this), DialogTone.Question,
                        kind == ContentKind.Descriptions ? Strings.Settings_DescriptionsOffTitle : Strings.Settings_ImageTextsOffTitle,
                        L10n.Format(Strings.Settings_ContentOffQuestion, amount), Strings.Dialog_RemoveFromNextcloud, Strings.Dialog_LeaveInNextcloud,
                        Strings.Common_Cancel, DialogChoice.Close);
                    if (answer == DialogChoice.Close)
                    {
                        Show(session);
                        Say(Strings.Settings_NothingChanged);
                        return;
                    }
                    target = answer == DialogChoice.Primary ? ContentSwitch.Remove : ContentSwitch.Off;
                }
            }
            if (target == current)
            {
                Show(session);
                Say(Strings.Settings_NoChange);
                return;
            }
            // Taken after the question - the background may have started a run while it was open
            using (var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings))))
            {
                if (reservation is null)
                {
                    Show(session);
                    Say(session.Runs.BusyText);
                    return;
                }
                var after = kind == ContentKind.Descriptions ? before with { Descriptions = target } : before with { ImageTexts = target };
                AnalysisSettings.Save(ctx.Locations.ConfigFile, after);
                session.Log.Info("Settings", $"{(kind == ContentKind.Descriptions ? "Descriptions" : "Image texts")}: {AnalysisSettings.Key(target)}" +
                    (target == ContentSwitch.Remove ? $" ({onServer} of ours on the server are removed at the next sync)" : ""));
                session.Reload();
            }
            Show(session);
            var name = KindName(kind);
            Say(target switch
            {
                ContentSwitch.On => L10n.Format(Strings.Settings_ContentOn, name),
                ContentSwitch.Remove => L10n.Format(Strings.Settings_ContentOffRemove, name),
                _ when onServer > 0 => L10n.Format(Strings.Settings_ContentOffKeep, name),
                _ => L10n.Format(Strings.Settings_ContentOff, name),
            });
            if (target == ContentSwitch.On)
            {
                session.Background.CompareSoon(); // the existing ones go up with the next run, also in the background
            }
            else if (target == ContentSwitch.Remove)
            {
                _ = session.ManualSync.RunAsync(); // try now; otherwise the synchronisation takes them off later by itself
            }
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Show(session);
            Say(Strings.Common_NotSaved); // the details are in the log
            session.Log.Error("Settings", "Descriptions / image texts not saved", ex);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void Own_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            await ChangeOwnAsync(OwnBox.IsChecked == true);
        }
    }

    /// <summary>
    /// Own sentences on or off: off only hides the editing - the own sentences written before stay, here and in Nextcloud;
    /// nothing to ask, nothing to send.
    /// </summary>
    internal async Task ChangeOwnAsync(bool on)
    {
        if (_busy || _session?.Context is not { } ctx)
        {
            return;
        }
        var session = _session;
        var before = ctx.Config.Analysis;
        if (before.OwnDescriptions == on)
        {
            Show(session);
            Say(Strings.Settings_NoChange);
            return;
        }
        _busy = true;
        try
        {
            using (var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings))))
            {
                if (reservation is null)
                {
                    Show(session);
                    Say(session.Runs.BusyText);
                    return;
                }
                await Task.Run(() => AnalysisSettings.Save(ctx.Locations.ConfigFile, before with { OwnDescriptions = on }));
                session.Log.Info("Settings", $"Own descriptions: {(on ? "on" : "off")}");
                session.Reload();
            }
            Show(session);
            Say(on ? Strings.Settings_OwnDescriptionsOn : Strings.Settings_OwnDescriptionsOff);
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or InvalidOperationException)
        {
            Show(session);
            Say(Strings.Common_NotSaved); // the details are in the log
            session.Log.Error("Settings", "Own descriptions not saved", ex);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Say(string text)
    {
        Info.Text = text;
        Info.Visibility = Visibility.Visible;
    }
}

using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Setup card "File formats": a tick per format, grouped (photos, GIFs, videos, RAW), and
/// the largest file per kind (photos with GIFs, RAW, videos; empty = no limit). Saving writes config.json → files
/// (comments stay), reloads the session and reads the selected folders in again, so that files of a newly ticked format
/// are known at once. RAW files still wait for their own review round (analysis page).
/// </summary>
public partial class FormatsPanel : UserControl
{
    private readonly Dictionary<MediaFormat, CheckBox> _formats = [];
    private readonly Dictionary<FormatGroup, CheckBox> _groups = [];
    private AppSession? _session;
    private bool _busy;
    private bool _rawCodec = true;

    public FormatsPanel()
    {
        InitializeComponent();
        foreach (var group in Enum.GetValues<FormatGroup>())
        {
            var formats = MediaFormats.InGroup(group).ToList();
            var box = Spacing.ApplyInList(new CheckBox { Content = GroupName(group) }, Groups.Children.Count, Spacing.Option);
            AutomationProperties.SetAutomationId(box, "FormatGroup" + group);
            // Checked/Unchecked, not Click: UI Automation (screen readers, the UI tests) toggles without a click. From
            // "some" (indeterminate) a toggle switches the whole group off, as WPF toggles a two-state box.
            void Group(bool on)
            {
                if (_refreshing)
                {
                    return;
                }
                _refreshing = true;
                foreach (var f in formats)
                {
                    _formats[f].IsChecked = on;
                }
                _refreshing = false;
                Refresh();
            }
            box.Checked += (_, _) => Group(true);
            box.Unchecked += (_, _) => Group(false);
            _groups[group] = box;
            Groups.Children.Add(box);
            var wrap = Spacing.Apply(new WrapPanel(), Spacing.IndentOption);
            foreach (var f in formats)
            {
                var cb = Spacing.Apply(new CheckBox { Content = f.Key.ToUpperInvariant(), MinWidth = 0 }, Spacing.FlowItem);
                AutomationProperties.SetAutomationId(cb, "Format_" + f.Key);
                cb.Checked += (_, _) => Refresh();
                cb.Unchecked += (_, _) => Refresh();
                _formats[f] = cb;
                wrap.Children.Add(cb);
            }
            if (formats.Count == 1)
            {
                continue; // GIF: the group box is the format
            }
            var expander = Spacing.Apply(new Expander { Header = L10n.Format(Strings.Formats_Single, formats.Count), Content = wrap }, Spacing.IndentOption);
            AutomationProperties.SetAutomationId(expander, "FormatsExpand" + group);
            Groups.Children.Add(expander);
        }
    }

    /// <summary>Saved: the session was reloaded (pages that count files read them anew).</summary>
    public event Action? Saved;

    private static string GroupName(FormatGroup g) => g switch
    {
        FormatGroup.Photos => Strings.Formats_Group_Photos,
        FormatGroup.Gif => Strings.Formats_Group_Gif,
        FormatGroup.Videos => Strings.Formats_Group_Videos,
        _ => Strings.Formats_Group_Raw,
    };

    /// <summary>The settings shown last and what the boxes held right after (null: nothing shown yet).</summary>
    private (string Settings, string Boxes)? _shown;

    /// <summary>The formats ticked and the three limits as the boxes hold them now.</summary>
    private string Boxes() => string.Concat(_formats.Values.Select(cb => cb.IsChecked == true ? '1' : '0'))
        + "|" + PhotoLimit.Text + "|" + RawLimit.Text + "|" + VideoLimit.Text;

    private string Key(FileSettings files) => string.Concat(_formats.Keys.Select(f => files.IsOn(f) ? '1' : '0'))
        + "|" + files.PhotoMegabytes.ToString(CultureInfo.InvariantCulture) + "|" + files.RawMegabytes.ToString(CultureInfo.InvariantCulture)
        + "|" + files.VideoMegabytes.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Shows the settings in effect (config.json → files). Shown again while they are still the ones shown, boxes the
    /// user changed and did not apply yet stay as they are (the page reloads also without the user's doing).
    /// </summary>
    public async void Show(AppSession session)
    {
        _session = session;
        var files = session.Context?.Config.Files ?? FileSettings.Default;
        var key = Key(files);
        if (_shown is not { } shown || shown.Settings != key || Boxes() == shown.Boxes)
        {
            foreach (var (f, cb) in _formats)
            {
                cb.IsChecked = files.IsOn(f);
            }
            PhotoLimit.Text = LimitText(files.PhotoMegabytes);
            RawLimit.Text = LimitText(files.RawMegabytes);
            VideoLimit.Text = LimitText(files.VideoMegabytes);
            _shown = (key, Boxes());
        }
        IsEnabled = session.Context is not null;
        Refresh();
        CheckingCodec = true;
        try
        {
            _rawCodec = await Task.Run(() => CodecPanel.IsInstalled(Codec.Raw));
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            _rawCodec = false;
            session.Log.Warn("Codecs", "RAW decoder not checked: " + e.Message);
        }
        finally
        {
            CheckingCodec = false;
        }
        Refresh();
    }

    /// <summary>The check for Windows' RAW extension runs (the page bench waits for it).</summary>
    internal bool CheckingCodec { get; private set; }

    private static string LimitText(int megabytes) => megabytes == 0 ? "" : megabytes.ToString(CultureInfo.CurrentCulture);

    private bool _refreshing; // group and format boxes set each other: no echo

    /// <summary>Group boxes: ticked, empty or "some"; the RAW note while a RAW format is ticked.</summary>
    private void Refresh()
    {
        if (_refreshing)
        {
            return;
        }
        _refreshing = true;
        foreach (var (group, box) in _groups)
        {
            var states = MediaFormats.InGroup(group).Select(f => _formats[f].IsChecked == true).ToList();
            box.IsChecked = states.All(x => x) ? true : states.Any(x => x) ? null : false;
        }
        _refreshing = false;
        var raw = MediaFormats.InGroup(FormatGroup.Raw).Any(f => _formats[f].IsChecked == true);
        RawNote.Visibility = raw ? Visibility.Visible : Visibility.Collapsed;
        RawCodecText.Visibility = RawStoreButton.Visibility = raw && !_rawCodec ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RawStore_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null)
        {
            var failed = CodecPanel.OpenStore(_session, Codec.Raw);
            RawStoreStatus.Text = failed ?? "";
            RawStoreStatus.Visibility = failed is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>Empty = no limit (0); otherwise a whole number from 1 to <see cref="FileSettings.MaxMegabytes"/>.</summary>
    private bool TryLimit(TextBox box, string name, out int megabytes)
    {
        var text = box.Text.Trim();
        if (text.Length == 0)
        {
            megabytes = 0;
            return true;
        }
        if (int.TryParse(text, NumberStyles.None, CultureInfo.CurrentCulture, out megabytes) && megabytes is >= 1 and <= FileSettings.MaxMegabytes)
        {
            return true;
        }
        Info.Text = L10n.Format(Strings.Formats_BadLimit, name, FileSettings.MaxMegabytes);
        return false;
    }

    private static string English(int megabytes) => megabytes == 0 ? "no limit" : megabytes.ToString(CultureInfo.InvariantCulture) + " MB";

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
        var formats = _formats.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key.Key).ToHashSet(StringComparer.Ordinal);
        if (formats.Count == 0)
        {
            Info.Text = Strings.Formats_NoneOn;
            return;
        }
        if (!TryLimit(PhotoLimit, Strings.Formats_LimitPhotos, out var photos) || !TryLimit(RawLimit, Strings.Formats_LimitRaw, out var raw)
            || !TryLimit(VideoLimit, Strings.Formats_LimitVideos, out var videos))
        {
            return;
        }
        var after = new FileSettings(formats, photos, raw, videos);
        if (after.Equals(ctx.Config.Files))
        {
            Info.Text = Strings.Settings_NoChange;
            return;
        }
        // Held until the selection is read in again (a run started in between would miss the new formats)
        using var reservation = _session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Settings)));
        if (reservation is null)
        {
            Info.Text = _session.Runs.BusyText;
            return;
        }
        _busy = true;
        SaveButton.IsEnabled = false;
        try
        {
            FileSettings.Save(ctx.Locations.ConfigFile, after);
            _session.Log.Info("Settings", $"Files: formats {string.Join(", ", MediaFormats.All.Where(after.IsOn).Select(f => f.Key))}; " +
                $"largest file: photos {English(photos)}, RAW {English(raw)}, videos {English(videos)}");
            _session.Reload();
            Info.Text = Strings.Formats_Scanning;
            if (_session.Context is { } now)
            {
                // files of a newly ticked format are known at once (counts on the analysis page, RAW sample)
                var count = await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    now.ScanSelection(c, DateTimeOffset.UtcNow);
                    return FileSelection.InFolders(c.Files(), now.Config).Count(f => now.Config.Files.Knows(f.RemotePath));
                });
                Info.Text = L10n.Format(Strings.Formats_Saved, L10n.Plural(count, Strings.Common_Files_One, Strings.Common_Files_Other));
            }
            Saved?.Invoke();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Info.Text = ErrorText.Line(ex, Strings.Common_NotSaved);
            _session.Log.Error("Settings", "File formats not saved", ex);
        }
        finally
        {
            _busy = false;
            SaveButton.IsEnabled = true;
        }
    }
}

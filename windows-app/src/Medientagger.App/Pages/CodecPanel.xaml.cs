using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Which extensions of Windows (HEIF, HEVC, WebP) are installed and how many files of the selection need a missing one
/// (hint only when such files are in the selection, with their number; a button opens the Store
/// page - the program installs nothing itself). The files are counted in the catalog, which the folder selection fills.
/// </summary>
public partial class CodecPanel : UserControl
{
    private int _shown;

    public CodecPanel() => InitializeComponent();

    /// <param name="session">For the log.</param>
    /// <param name="all">Diagnostics: every extension with its state. Setup assistant: only missing ones that files of the
    /// selection need - the panel stays hidden when there are none.</param>
    public async Task ShowAsync(AppSession session, bool all)
    {
        ArgumentNullException.ThrowIfNull(session);
        var gen = ++_shown;
        var (files, installed) = await Task.Run(() => (Count(session), Enum.GetValues<Codec>().ToDictionary(c => c, c => Probe(session, c))));
        if (gen != _shown)
        {
            return;
        }
        var missing = MediaCodecs.Missing(files, c => installed[c]);
        Lines.Children.Clear();
        StatusBox.Show(StoreBox, StoreStatus, "");
        if (!all && missing.Count == 0)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        // two paragraphs (one of 174 characters)
        Intro.Text = (all ? Strings.Codec_IntroAll : Strings.Codec_Intro) + "\n" + Strings.Codec_IntroSkip;
        foreach (var codec in Enum.GetValues<Codec>())
        {
            var need = missing.FirstOrDefault(m => m.Codec == codec);
            if (!all && need is null)
            {
                continue;
            }
            var text = installed[codec] ? L10n.Format(Strings.Codec_Present, CodecName(codec))
                : need is null ? L10n.Format(Strings.Codec_MissingUnused, CodecName(codec))
                : L10n.Format(codec == Codec.Hevc ? Strings.Codec_MissingPaid : Strings.Codec_Missing, CodecName(codec),
                    L10n.Plural(need.Files, Strings.Codec_Files_One, Strings.Codec_Files_Other));
            var line = Spacing.Apply(new TextBlock { Text = text }, Spacing.Block);
            line.SetResourceReference(StyleProperty, "Body");
            AutomationProperties.SetAutomationId(line, "Codec" + codec);
            Lines.Children.Add(line);
            if (need is not null) // missing and needed: no Store button for an extension no file needs
            {
                var store = Spacing.Apply(new Button { Content = Strings.Codec_Store, HorizontalAlignment = HorizontalAlignment.Left }, Spacing.Content);
                AutomationProperties.SetAutomationId(store, "CodecStore" + codec);
                var c = codec;
                store.Click += (_, _) => StatusBox.Show(StoreBox, StoreStatus, OpenStore(session, c) ?? "");
                Lines.Children.Add(store);
            }
        }
        Visibility = Visibility.Visible;
        var summary = string.Join(", ", missing.Select(m => $"{m.Codec} ({m.Files} files)"));
        if (missing.Count > 0 && summary != _logged)
        {
            _logged = summary; // once per state, not on every refresh of a page
            session.Log.Info("Codecs", "Missing extensions for files of the selection: " + summary);
        }
    }

    private static string? _logged;

    private static string CodecName(Codec codec) => codec switch
    {
        Codec.Heif => Strings.Codec_Name_Heif,
        Codec.Hevc => Strings.Codec_Name_Hevc,
        Codec.Raw => Strings.Codec_Name_Raw,
        _ => Strings.Codec_Name_Webp,
    };

    private static CodecFiles Count(AppSession session)
    {
        try
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            return c.CountCodecFiles(session.Context?.Config.Files);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            session.Log.Warn("Codecs", "Catalog not readable: " + e.Message);
            return new CodecFiles(0, 0, 0);
        }
    }

    private static bool Probe(AppSession session, Codec codec)
    {
        try
        {
            return IsInstalled(codec);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or InvalidCastException)
        {
            session.Log.Warn("Codecs", $"{codec}: not determinable ({e.Message}) - shown as missing");
            return false;
        }
    }

    /// <summary>Opens the Store page of an extension.</summary>
    /// <returns>null when it opened; otherwise what to tell the user (e.g. on a Windows without the Store app) - not only
    /// a line in the log.</returns>
    internal static string? OpenStore(AppSession session, Codec codec)
    {
        var uri = MediaCodecs.StoreUri(codec); // a fixed address of the Store app, nothing from outside
        try
        {
            StartProcess(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true })?.Dispose();
            session.Log.Info("Codecs", $"Store page opened: {codec} ({MediaCodecs.StoreId(codec)})");
            return null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            session.Log.Warn("Codecs", $"Store page not opened: {codec}: {e.Message}");
            return L10n.Format(Strings.Codec_StoreFailed, CodecName(codec));
        }
    }

    /// <summary>Whether an extension of Windows is installed (tests replace it: what the PC running them has installed
    /// must not decide a test).</summary>
    internal static Func<Codec, bool> IsInstalled { get; set; } = MediaCodecs.IsInstalled;

    /// <summary>Starts the program for the Store address (tests replace it: the Store never opens there).</summary>
    internal static Func<ProcessStartInfo, Process?> StartProcess { get; set; } = Process.Start;
}

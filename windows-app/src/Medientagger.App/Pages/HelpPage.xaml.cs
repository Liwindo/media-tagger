using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The page "Help": the way through the app in five steps (the overview has the next step), the guide on GitHub, the
/// report for a problem report (<see cref="ProblemReport"/>: shown on the page first, then copied, and the form on GitHub
/// opened with its short fields filled in), the way to the log, and the privacy notice. Nothing opens without a click.
/// </summary>
public partial class HelpPage : UserControl, IPage
{
    /// <summary>The guide: the project page on GitHub from its part "First steps" (fixed https address).</summary>
    internal const string GuidePage = "https://github.com/Liwindo/media-tagger#first-steps";

    /// <summary>Where a problem is reported: a new issue of the project on GitHub (fixed https address; the query names
    /// the form and fills in its short fields).</summary>
    internal const string ProblemForm = "https://github.com/Liwindo/media-tagger/issues/new";

    private readonly AppSession _session;
    private readonly Action<string> _navigate;
    private string _report = "";
    private string _formQuery = "";

    public HelpPage(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
    }

    /// <summary>Where "Open privacy notice" leads; tests point it at a missing file.</summary>
    internal string PrivacyFile { get; set; } = SetupPage.DefaultPrivacyFile;

    public void OnShown()
    {
    }

    private void ToOverview_Click(object sender, RoutedEventArgs e) => _navigate("overview");

    private void ToDiagnostics_Click(object sender, RoutedEventArgs e) => _navigate("diagnostics");

    private void Guide_Click(object sender, RoutedEventArgs e) => StatusBox.Show(GuideBox, GuideStatus, Open(GuidePage, "Guide") ?? "");

    /// <summary>"Report a problem": builds the report and shows it on the page; nothing opens yet.</summary>
    private async void Problem_Click(object sender, RoutedEventArgs e)
    {
        ProblemButton.IsEnabled = false;
        try
        {
            (_report, _formQuery) = await BuildReportAsync();
            ReportText.Text = _report;
            StatusBox.Show(ReportBox, ReportStatus, "");
            ReportPanel.Visibility = Visibility.Visible;
            ReportPanel.BringIntoView();
            _session.Log.Info("Help", "Problem report shown");
        }
        finally
        {
            ProblemButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Copies the report and opens the form on GitHub with the four short fields filled in; the box under the report says
    /// what happened (a browser that does not start: first that, with the address to open by hand).
    /// </summary>
    private void ReportCopy_Click(object sender, RoutedEventArgs e)
    {
        bool copied;
        try
        {
            DiagnosePage.SetClipboard(_report);
            copied = true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            copied = false; // the report can still be selected in its box
        }
        // without a browser: the form's short address, to type by hand - copying the long one would replace the report
        // on the clipboard - and what to do there instead of "copied, paste it into the form"
        var failed = Open(ProblemForm + "?" + _formQuery, "Form for problem reports", ProblemForm);
        var outcome = !copied ? Strings.Help_ReportCopyFailed : failed is null ? Strings.Help_ReportCopied : Strings.Help_ReportCopiedOpenYourself;
        StatusBox.Show(ReportBox, ReportStatus, failed is null ? outcome : failed + "\n" + outcome);
    }

    private void ReportClose_Click(object sender, RoutedEventArgs e) => ReportPanel.Visibility = Visibility.Collapsed;

    /// <summary>
    /// The report (<see cref="ProblemReport.Text"/>) and the query of the form's address from what the app knows: version,
    /// Windows, graphics card, memory, Ollama, models, the settings that change the analysis, and the log; the private
    /// words are the user's, computer's, server's and account's names and the parts of the chosen folders.
    /// </summary>
    internal async Task<(string Text, string Query)> BuildReportAsync()
    {
        var ctx = _session.Context;
        Version? ollama = null;
        try
        {
            ollama = await _session.ReadOllamaVersion();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or IOException)
        {
            _session.Log.Warn("Help", "Ollama version for the problem report not read: " + ex.Message);
        }
        var facts = new ProblemFacts
        {
            AppVersion = $"{AppVersion.Text} ({Edition})",
            Windows = Environment.OSVersion.Version.ToString(),
            Gpus = ReadGpus(),
            RamBytes = HardwareCheck.TotalRam(),
            OllamaVersion = ollama?.ToString(3),
            OllamaStart = OllamaStartText(_session.OllamaState) + (_session.Settings.BindOllama ? ", bound to the app" : ""),
            Models = ctx is null ? [] : [ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel],
            Digests = _session.Settings.ModelDigests,
            Settings = ctx is null ? [] : SettingsOf(ctx.Config, _session.Settings),
        };
        var words = PrivateWords(ctx);
        var log = _session.Log;
        var text = await Task.Run(() => ProblemReport.Text(facts, log.ReadRecent(ProblemReport.LogEntries), words, DateTimeOffset.Now));
        return (text, ProblemReport.FormQuery(facts, words));
    }

    /// <summary>The graphics cards (tests put in their own).</summary>
    internal Func<IReadOnlyList<GpuInfo>> ReadGpus { get; set; } = HardwareCheck.ReadGpus;

    private const string Edition = "public";

    private static string OllamaStartText(OllamaStart? start) => start switch
    {
        OllamaStart.Started => "started by the app",
        OllamaStart.AlreadyRunning => "already running",
        OllamaStart.NotInstalled => "not installed",
        OllamaStart.Failed => "start failed",
        _ => "not checked yet",
    };

    // the settings that change which files are analysed and how (English, invariant)
    private static List<string> SettingsOf(AppConfig config, LocalSettings settings)
    {
        var a = config.Analysis;
        var f = config.Files;
        var list = new List<string>
        {
            $"tag language {a.TagLanguage}",
            $"strictness {a.Strictness}",
            $"names on all image types {(a.NamesOnAllTypes ? "on" : "off")}",
            string.Create(CultureInfo.InvariantCulture, $"error limit {a.ErrorLimit.Rate:0.###}"),
            $"formats {string.Join(" ", f.Formats.Order(StringComparer.Ordinal))}",
            $"size limits photo {Limit(f.PhotoMegabytes)}, RAW {Limit(f.RawMegabytes)}, video {Limit(f.VideoMegabytes)}",
            $"new photos {settings.NewPhotos}",
            $"language {L10n.Current}",
        };
        if (a.DisabledAreas.Count > 0)
        {
            list.Add($"areas off {string.Join(" ", a.DisabledAreas.Order())}");
        }
        return list;

        static string Limit(int megabytes) => megabytes > 0 ? string.Create(CultureInfo.InvariantCulture, $"{megabytes} MB") : "none";
    }

    // what must never reach GitHub even by accident: names of the user, the PC, the server and the account, and every part
    // of the chosen folders (paths themselves are replaced by ProblemReport.Clean)
    private static List<string> PrivateWords(AppContextInfo? ctx)
    {
        var words = new List<string> { Environment.UserName, Environment.MachineName };
        if (ctx is not null)
        {
            words.Add(ctx.Account.User);
            words.Add(ctx.Account.Url.Host);
            words.AddRange(ctx.Config.SelectedFolders.Concat(ctx.Config.ExcludedFolders).Concat(ctx.Config.Sample.PhotoFolders).Append(ctx.Config.Sample.MemeFolder ?? "")
                .SelectMany(p => p.Split('/', '\\', StringSplitOptions.RemoveEmptyEntries)));
        }
        return words;
    }

    /// <summary>Opens a fixed page in the browser; null, or - when Windows cannot start it - the text with the address to
    /// open by hand (<paramref name="shown"/>, else the page's own).</summary>
    private string? Open(string page, string what, string? shown = null)
    {
        try
        {
            SetupPage.StartProcess(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
            _session.Log.Info("Help", what + " opened in the browser");
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _session.Log.Warn("Help", what + " not opened: " + ex.Message);
            return L10n.Format(Strings.Help_OpenFailed, shown ?? page);
        }
    }

    private void Privacy_Click(object sender, RoutedEventArgs e) =>
        StatusBox.Show(PrivacyBox, PrivacyStatus, SetupPage.OpenPrivacyNotice(PrivacyFile, _session.Log, "Help") ?? "");
}

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// One row of the log view. Its texts are computed when the row is made, in the page's language (translated in a
/// getter, a binding could read them in another language - the English page showed German times). Date and time in the
/// European format in every language.
/// </summary>
public sealed record LogRow
{
    /// <summary>Day and month first, 24 hours - the same in every UI language.</summary>
    internal const string ShortTime = Times.DayAndTime;

    internal const string LongTime = Times.DateAndTime;

    private LogRow(LogEntry entry)
    {
        Entry = entry;
        var local = entry.Time.ToLocalTime();
        Time = local.ToString(ShortTime, CultureInfo.InvariantCulture);
        LevelText = entry.Level switch
        {
            LogLevel.Error => Strings.Diagnose_LevelError,
            LogLevel.Warning => Strings.Diagnose_LevelWarning,
            _ => Strings.Diagnose_LevelInfo,
        };
        Summary = Entry.Message.Split('\n', 2)[0];
        Full = $"{local.ToString(LongTime, CultureInfo.InvariantCulture)}  {LevelText}  {Area}\n{Entry.Message}";
        AutomationText = $"{Time} {LevelText} {Area}: {Summary}";
    }

    public static LogRow Of(LogEntry entry) => new(entry);

    public LogEntry Entry { get; }

    public string Time { get; }

    public LogLevel Level => Entry.Level;

    public string LevelText { get; }

    public string Area => Entry.Area;

    public string Summary { get; }

    public string Full { get; }

    public string AutomationText { get; }

    // Used by UI Automation / screen readers as the list item's name.
    public override string ToString() => AutomationText;
}

public partial class DiagnosePage : UserControl, IPage
{
    private const int MaxLogRows = 1000;
    private readonly AppSession _session;
    private readonly Action<string>? _navigate;
    private Action? _cancel;
    private bool _loadingLog;
    private bool _tokenMissing;

    /// <summary>The font of the log's entries (the hint before an entry is chosen keeps the page's font).</summary>
    private static readonly System.Windows.Media.FontFamily CodeFont = new("Cascadia Mono, Consolas");

    /// <param name="navigate">Opens another place of the app ("setup#token"); null: the outcome shows no links.</param>
    public DiagnosePage(AppSession session, Action<string>? navigate = null)
    {
        _session = session;
        _navigate = navigate;
        InitializeComponent();
        SetBusy(false);
    }


    public async void OnShown()
    {
        ShowResult(null);
        await RefreshLogAsync();
    }

    // UI state is read here, on the UI thread; the work delegate runs on a thread-pool thread and must not touch controls.
    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        var withOllama = WithOllama.IsChecked == true;
        await RunAsync(withOllama ? "Connection check (with Ollama)" : "Connection check",
            (ctx, report, ct) => Checks.RunConnectionCheckAsync(ctx, _session.Vault, report, withOllama, null, null, ct));
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cancel?.Invoke();

    private Progress<CheckStep> Reporter(string name) => new(step =>
    {
        var mark = step.Ok switch { true => "✓", false => "✗", null => "•" };
        _tokenMissing |= step.Key == nameof(Strings.Check_NoToken);
        Results.Items.Add($"{mark} {step.Text}");
        Results.ScrollIntoView(Results.Items[^1]);
        ShowResult(null);
        _session.Log.Write(step.Ok == false ? LogLevel.Error : LogLevel.Info, "Diagnostics", $"{name}: {mark} {step.Message.English}");
    });

    /// <summary>The outcome of a test as a message box above its lines (the file ID test ended without a summary);
    /// null = none yet. The hint "no result yet" shows only while there is neither.</summary>
    private void ShowResult(string? text)
    {
        if (text is not null)
        {
            StatusBox.Show(ResultBox, ResultText, text);
        }
        NoResult.Visibility = Results.Items.Count == 0 && ResultBox.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task RunAsync(string name, Func<AppContextInfo, IProgress<CheckStep>, CancellationToken, Task<bool>> work)
    {
        Tabs.SelectedItem = ResultsTab;
        Results.Items.Clear();
        _tokenMissing = false;
        StatusBox.Show(ResultBox, ResultText, "");
        var ctx = _session.Context;
        if (ctx is null)
        {
            ShowResult("✗ " + (_session.Problem ?? Strings.Diagnose_NoConfig));
            _session.Log.Error("Diagnostics", $"{name}: no configuration");
            return;
        }
        _session.Log.Info("Diagnostics", $"{name} started");
        // Progress<T> captures the current SynchronizationContext: created here (UI thread), its callbacks
        // are marshalled back to the UI thread even when Report() is called from the background work.
        var report = Reporter(name);
        using var cts = new CancellationTokenSource();
        _cancel = cts.Cancel;
        SetBusy(true);
        try
        {
            var ok = await Task.Run(() => work(ctx, report, cts.Token));
            ShowResult(ok ? Strings.Diagnose_Passed : Strings.Diagnose_Failed);
            if (!ok && _tokenMissing)
            {
                // the other tests need the token: the way to the card where it is entered
                TextLink.Show(ResultText, Strings.Diagnose_Failed, Strings.Common_ToSetting, "setup#token", _navigate, "TokenLink");
            }
            _session.Log.Write(ok ? LogLevel.Info : LogLevel.Error, "Diagnostics", $"{name} finished: {(ok ? "passed" : "NOT passed")}");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ShowResult("⚠ " + Strings.Diagnose_Cancelled);
            _session.Log.Warn("Diagnostics", $"{name} cancelled");
        }
        // A timeout (HttpClient.Timeout, a cancellation nobody asked for) and a file error (the file ID test
        // writes into the project) are errors with a message, not "cancelled" and not the general error dialog
        catch (Exception ex) when (ex is ServerApiException or VisionException or ImageException or HttpRequestException or CredentialException
                                       or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            ShowResult(ErrorText.Line(ex, Strings.Diagnose_StoppedError));
            _session.Log.Error("Diagnostics", $"{name} stopped by an error", ex);
        }
        finally
        {
            _cancel = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        BusyRow.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CheckButton.IsEnabled = !busy;
    }

    // ---- log view ----------------------------------------------------------------------------------

    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs && Tabs.SelectedItem == LogTab)
        {
            await RefreshLogAsync();
        }
        else if (e.OriginalSource == Tabs && Tabs.SelectedItem == CodecTab)
        {
            await ShowCodecsAsync();
        }
    }

    private async void CodecRecheck_Click(object sender, RoutedEventArgs e) => await ShowCodecsAsync();

    /// <summary>The extensions, then when they were checked - "check again" with the same outcome would otherwise look
    /// like nothing happened.</summary>
    private async Task ShowCodecsAsync()
    {
        await Codecs.ShowAsync(_session, all: true);
        CodecChecked.Text = L10n.Format(Strings.Codec_Checked, DateTime.Now);
    }

    private async void LogFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            await RefreshLogAsync();
        }
    }

    private async void LogRefresh_Click(object sender, RoutedEventArgs e) => await RefreshLogAsync();

    private async Task RefreshLogAsync()
    {
        if (_loadingLog)
        {
            return;
        }
        _loadingLog = true;
        var min = LogFilter.SelectedIndex switch { 1 => LogLevel.Warning, 2 => LogLevel.Error, _ => LogLevel.Info };
        var log = _session.Log;
        try
        {
            var (entries, errors24h) = await Task.Run(() =>
            {
                var list = log.ReadRecent(MaxLogRows, min);
                var since = DateTimeOffset.Now.AddHours(-24);
                var errs = log.ReadRecent(MaxLogRows, LogLevel.Error).Count(x => x.Time >= since);
                return (list, errs);
            });
            var selected = (LogList.SelectedItem as LogRow)?.Entry;
            LogList.ItemsSource = entries.Select(LogRow.Of).ToList();
            LogEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (selected is not null)
            {
                LogList.SelectedItem = LogList.Items.Cast<LogRow>().FirstOrDefault(r => r.Entry == selected);
            }
            var count = L10n.Plural(entries.Count, Strings.Diagnose_LogCount_One, Strings.Diagnose_LogCount_Other);
            LogInfo.Text = L10n.Format(entries.Count >= MaxLogRows ? Strings.Diagnose_LogNewest : Strings.Diagnose_LogAllShown, count, AppLog.RetentionDays);
            LogInfo.ToolTip = L10n.Format(Strings.Diagnose_LogFolderTip, log.Directory);
            LogBadge.Visibility = errors24h > 0 ? Visibility.Visible : Visibility.Collapsed;
            LogBadgeText.Text = L10n.Plural(errors24h, Strings.Diagnose_ErrorBadge_One, Strings.Diagnose_ErrorBadge_Other);
        }
        finally
        {
            _loadingLog = false;
        }
    }

    private void LogList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CopyStatus.Text = "";
        if (LogList.SelectedItem is LogRow row)
        {
            LogDetail.Text = row.Full;
            LogDetail.FontFamily = CodeFont;
            CopyEntryButton.IsEnabled = true;
        }
        else
        {
            LogDetail.Text = Strings.Diagnose_LogDetailHint;
            LogDetail.ClearValue(FontFamilyProperty);
            CopyEntryButton.IsEnabled = false;
        }
    }

    /// <summary>Copies the selected entry and says so, also when the clipboard is held by another program.</summary>
    private void CopyEntry_Click(object sender, RoutedEventArgs e)
    {
        if (LogList.SelectedItem is not LogRow row)
        {
            return;
        }
        try
        {
            SetClipboard(row.Full);
            CopyStatus.Text = Strings.Diagnose_Copied;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            CopyStatus.Text = Strings.Diagnose_CopyFailed; // the text can still be selected in the detail box
        }
    }

    /// <summary>Puts a text on the clipboard (tests replace it: they never touch the user's clipboard).</summary>
    internal static Action<string> SetClipboard { get; set; } = Clipboard.SetText;

    private void LogFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _session.Log.Directory;
        Directory.CreateDirectory(dir);
        // explorer.exe from the Windows directory, folder passed as a single argument (no shell parsing).
        var psi = new ProcessStartInfo(WindowsPrograms.Explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(dir);
        Process.Start(psi)?.Dispose();
    }
}

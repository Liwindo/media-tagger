using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>
/// Runs without a click (setup → "Neue Fotos"): every minute it asks <see cref="BackgroundPolicy"/>
/// whether to start; a background run continues the full run (once the user started it by hand) and analyses new photos.
/// While it runs it watches every 2 s and pauses as soon as the PC is used again (idle mode), on battery, or when the user
/// switched to "nur von Hand". Lives on the UI thread (DispatcherTimer); the run itself is <see cref="RunController"/>.
/// </summary>
public sealed class BackgroundScheduler : IDisposable
{
    /// <summary>How often the start conditions are checked.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>How often a running background run checks whether the PC is used again.</summary>
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(2);

    /// <summary>After a run ended (done, nothing new, error) the next one starts at the earliest after this time.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(30);

    /// <summary>Compare the analysed files with the server at least this often (and after uploads were left over).</summary>
    public static readonly TimeSpan CatchUpEvery = TimeSpan.FromDays(1);

    private readonly AppSession _session;
    private readonly DispatcherTimer _check;
    private readonly DispatcherTimer _watch;
    private readonly SituationSettle _settle = new();
    private DateTime _restUntil = DateTime.MinValue;
    private DateTime? _lastCatchUp;
    private bool _checking;
    private bool _catchUpRequested;

    public BackgroundScheduler(AppSession session)
    {
        _session = session;
        _check = new DispatcherTimer { Interval = CheckEvery };
        _check.Tick += async (_, _) => await CheckAsync();
        _watch = new DispatcherTimer { Interval = WatchEvery };
        _watch.Tick += (_, _) => Watch();
        session.Runs.Started += OnStarted;
        session.Runs.Finished += OnFinished;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    // Raised on a thread of its own shortly before Windows goes to sleep: the run pauses in an orderly way (synchronously,
    // before the sleep) instead of losing the request in progress
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _watch.Dispatcher.Invoke(PauseForSleep);
        }
    }

    /// <summary>
    /// Stops the work of a run because the PC goes to sleep: a run by hand waits and goes on by itself after the wake-up
    /// (<see cref="RunController.Hold"/>), a background run pauses and starts again by its rules.
    /// </summary>
    internal void PauseForSleep()
    {
        var runs = _session.Runs;
        if (runs.IsRunning && !runs.IsPausing)
        {
            runs.Hold(LocalText.Of(nameof(Strings.Bg_Standby)), LocalText.Of(nameof(Strings.Situation_StandbyHelp)));
        }
    }

    /// <summary>Why the last check did (not) start a run - shown on the setup page.</summary>
    public LocalText LastReason { get; private set; } = LocalText.Of(nameof(Strings.Bg_NotChecked));

    /// <summary>When <see cref="LastReason"/> was determined.</summary>
    public DateTime? LastCheck { get; private set; }

    /// <summary>Raised after every check (the setup page shows <see cref="LastReason"/>).</summary>
    public event Action? Checked;

    public void Start() => _check.Start();

    /// <summary>The next background run compares the analysed files with the server (e.g. after a switch made them owe an upload).</summary>
    public void CompareSoon() => _lastCatchUp = null;

    /// <summary>Whether the next background run compares the analysed files with the server.</summary>
    internal bool ComparesNext => _lastCatchUp is not { } last || DateTime.Now - last > CatchUpEvery;

    /// <summary>A run compared the analysed files with the server and left nothing over: the next comparison waits a day.</summary>
    internal void MarkCompared() => _lastCatchUp = DateTime.Now;

    /// <summary>Checks now instead of waiting for the next minute (after a setting changed).</summary>
    public Task CheckNowAsync() => CheckAsync();

    private async Task CheckAsync()
    {
        if (_checking)
        {
            // an earlier check still awaits its background run, which can take hours: own tags do not wait for its end
            await _session.ManualSync.TickAsync();
            return;
        }
        _checking = true;
        try
        {
            var s = _session.Settings;
            var runs = _session.Runs;
            var now = DateTime.Now;
            LocalText reason;
            if (runs.IsBusy)
            {
                reason = runs.Reserved is { } other ? Wrap(nameof(Strings.Bg_Waits), other)
                    : LocalText.Of(runs.Kind == RunKind.Background ? nameof(Strings.Bg_Running) : nameof(Strings.Bg_RunActive));
            }
            else if (s.Mode != NewPhotosMode.Manual && s.FullRunStarted && now < _restUntil)
            {
                reason = LocalText.Of(nameof(Strings.Bg_NextCheck), _restUntil);
            }
            else
            {
                var check = await GatherAsync(now);
                var d = BackgroundPolicy.Decide(s.Mode, s.At, s.IdleNeeded, check);
                reason = d.Reason;
                if (d.Start)
                {
                    reason = await StartAsync(d);
                }
            }
            LastReason = reason;
            LastCheck = now;
            Checked?.Invoke();
            await _session.ManualSync.TickAsync(); // own tags still waiting for the server, whatever the mode
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>Reads what <see cref="BackgroundPolicy.Decide"/> needs; database and vault only when the cheap conditions allow a start.</summary>
    private async Task<BackgroundCheck> GatherAsync(DateTime now)
    {
        var s = _session.Settings;
        var ctx = _session.Context;
        var cheapOk = s.Mode != NewPhotosMode.Manual && s.FullRunStarted && ctx is not null;
        var released = false;
        var hasToken = false;
        Assessment? situation = null;
        var settling = false;
        if (cheapOk)
        {
            situation = (await _session.GuardFor(ctx!.Config.Ollama).CheckAsync(CancellationToken.None)).Verdict;
            settling = _settle.Settling(situation.Go);
            try
            {
                var limit = _session.ErrorLimit;
                var version = ctx!.PipelineVersion;
                released = await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    // the rule of the run start: a sample analysed with other settings releases nothing
                    return TagUploader.ReleasedForRun(c, limit, version);
                });
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                _session.Log.Warn("Background", "Release state not readable: " + ex.Message);
            }
            try
            {
                hasToken = _session.Vault.Load(ctx!.Account.Url) is not null;
            }
            catch (CredentialException)
            {
                hasToken = false;
            }
        }
        return new BackgroundCheck(
            FullRunStarted: s.FullRunStarted,
            Released: released,
            RunActive: _session.Runs.IsBusy,
            OllamaReady: OllamaUsable(_session.OllamaState),
            HasToken: hasToken,
            OnBattery: OnBattery,
            Idle: UserActivity.Idle,
            DisplayKeptOn: UserActivity.DisplayKeptOn,
            Now: now,
            LastTimedRun: s.LastTimedRunDate,
            OtherPcAnalyses: _session.UnacceptedOtherPcs.Count > 0,
            Situation: situation,
            SituationSettling: settling);
    }

    /// <summary>
    /// Whether a background run may start as far as Ollama is concerned (<see cref="AppSession.OllamaState"/>): once the
    /// check at the app start is done and Ollama is installed. A failed start no longer keeps the background away for
    /// good - every run asks Ollama again and starts it; the rest between runs keeps the tries apart.
    /// </summary>
    internal static bool OllamaUsable(OllamaStart? state) => state is not (null or OllamaStart.NotInstalled);

    private async Task<LocalText> StartAsync(BackgroundDecision d)
    {
        var runs = _session.Runs;
        if (runs.CannotStart(RunKind.Background, out var ctx, out var vocab, out var token) is { } why)
        {
            return LocalText.Raw(why);
        }
        if (d.RunDate is { } day)
        {
            // a timed run counts for its day even if it fails - it is not retried every minute
            _session.Settings.LastTimedRun = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                _session.SaveSettings();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _session.Log.Warn("Background", "Day of the last run not saved: " + ex.Message);
            }
        }
        _catchUpRequested = ComparesNext;
        LastReason = Wrap(nameof(Strings.Bg_RunningBecause), d.Reason);
        LastCheck = DateTime.Now;
        Checked?.Invoke();
        var outcome = await runs.RunAsync(RunKind.Background, ctx!, vocab!, token, _catchUpRequested, d.Reason);
        return outcome.Paused ? Wrap(nameof(Strings.Bg_Paused), outcome.PauseReason ?? ByHand) : LocalText.Raw(outcome.Text);
    }

    private void OnStarted(RunKind kind)
    {
        if (kind == RunKind.Background)
        {
            _watch.Start();
        }
    }

    private void OnFinished(RunOutcome outcome)
    {
        _watch.Stop();
        if (outcome.HeldBySituation)
        {
            _settle.Held();
        }
        if (outcome.Kind == RunKind.Trial)
        {
            return;
        }
        // a run that compared with the server (every run by hand; a background run when asked to) and left nothing over
        var compared = outcome.Kind is RunKind.Full or RunKind.Descriptions || _catchUpRequested;
        if (compared && outcome.Summary is not null && outcome.UploadPending == 0)
        {
            MarkCompared();
        }
        else if (outcome.UploadPending > 0)
        {
            _lastCatchUp = null; // catch the left-over uploads up with the next run
        }
        _catchUpRequested = false;
        if (!outcome.Paused)
        {
            _restUntil = DateTime.Now + Rest; // done, nothing new or failed: not again right away
        }
    }

    private void Watch()
    {
        var runs = _session.Runs;
        if (runs.Kind != RunKind.Background || runs.IsPausing)
        {
            return;
        }
        var s = _session.Settings;
        var why = s.Mode == NewPhotosMode.Manual ? LocalText.Of(nameof(Strings.Bg_SettingManual))
            : OnBattery ? LocalText.Of(nameof(Strings.Bg_Battery))
            : BackgroundPolicy.ShouldPause(s.Mode, UserActivity.Idle, UserActivity.DisplayKeptOn) ? LocalText.Of(nameof(Strings.Bg_InUse))
            : null;
        if (why is not null)
        {
            runs.Pause(why);
        }
    }

    /// <summary>"By hand" - the reason of a pause the user asked for.</summary>
    public static LocalText ByHand => LocalText.Of(nameof(Strings.Bg_ByHand));

    /// <summary>A text around another one ("waiting ({0})"), in the UI language and in English.</summary>
    private static LocalText Wrap(string key, LocalText inner) => new(L10n.Text(key, inner.Ui), L10n.InEnglish(key, inner.English));

    private static bool OnBattery =>
        System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Offline;

    public void Dispose()
    {
        _check.Stop();
        _watch.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; // a static event: kept alive otherwise
        _session.Runs.Started -= OnStarted;
        _session.Runs.Finished -= OnFinished;
    }
}

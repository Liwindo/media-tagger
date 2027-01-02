using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>
/// State shared by all pages: project root, configuration + Nextcloud account, token vault, Ollama launcher.
/// Created once on the UI thread; pages read it and call <see cref="Reload"/> after changing configuration.
/// </summary>
public sealed class AppSession : IDisposable
{
    public AppSession(bool startedAutomatically, AppLog log)
    {
        StartedAutomatically = startedAutomatically;
        Log = log;
        Runs = new RunController(this);
        Connections = new ConnectionState(this);
        ManualSync = new ManualTagSync(this);
        Background = new BackgroundScheduler(this);
        ReadOllamaVersion = () => new OllamaSetupFlow(this).InstalledVersionAsync();
        Reload();
    }

    /// <summary>Manual tags that are not on the server yet go up automatically ("Dateien" page and background check).</summary>
    public ManualTagSync ManualSync { get; }

    /// <summary>The Nextcloud server and the local Ollama as last checked (side bar of every window).</summary>
    public ConnectionState Connections { get; }

    /// <summary>The one analysis run at a time (analysis page and background scheduler).</summary>
    public RunController Runs { get; }

    /// <summary>Runs without a click (setup → "Neue Fotos"); started by the app once the window exists.</summary>
    public BackgroundScheduler Background { get; }

    public event Action? Changed;

    public AppLog Log { get; }

    /// <summary>Per-PC window preferences (not synced).</summary>
    public LocalSettings Settings { get; } = LocalSettings.Load(MedientaggerPaths.SettingsFile);

    public void SaveSettings() => Settings.Save(MedientaggerPaths.SettingsFile);

    /// <summary>
    /// The donation page (<see cref="Sponsoring.PageUri"/>) - with a page, the sidebar entry "Support", the donation part
    /// of the card "About" and the thanks after the first finished full run appear; null hides them. Tests set one or
    /// none (pages are built after that).
    /// </summary>
    public Uri? SponsorPage { get; internal set; } = Sponsoring.PageUri;


    /// <summary>What the window shows (<see cref="AppView"/>): "Simple" hides the parts only a specialist needs.</summary>
    public AppView View => Settings.ViewMode;

    /// <summary>Raised when <see cref="View"/> was switched: the window shows the navigation and the open page again.</summary>
    public event Action? ViewChanged;

    /// <summary>
    /// Switches the view and stores it - the only value this writes; every hidden setting keeps working with its value.
    /// The window follows in any case; a failure to store it is passed on so that the caller says "not saved".
    /// </summary>
    public void SetView(AppView view)
    {
        if (Settings.View == LocalSettings.Key(view))
        {
            return;
        }
        Settings.View = LocalSettings.Key(view);
        try
        {
            SaveSettings();
            Log.Info("Setup", view == AppView.Simple ? "View: simple" : "View: all functions");
        }
        finally
        {
            ViewChanged?.Invoke();
        }
    }

    /// <summary>The hidden settings in effect that differ from their default (none without settings to read).</summary>
    public IReadOnlyList<HiddenSetting> HiddenDeviations() =>
        Context is { } ctx ? HiddenSettings.Deviations(ctx.Config, Settings, Locations.PlacesChanged) : [];

    /// <summary>The UI language changed (setting or Nextcloud account): the app rebuilds the window in it.</summary>
    public event Action? LanguageChanged;

    /// <summary>Applies the language chosen by setting → Nextcloud account → Windows; raises <see cref="LanguageChanged"/> if it differs.</summary>
    public void UpdateLanguage()
    {
        var language = L10n.Resolve(Settings.Language, Settings.AccountLanguage, L10n.Windows);
        if (language == L10n.Current)
        {
            return;
        }
        L10n.Apply(language);
        Log.Info("App", "UI language: " + language);
        LanguageChanged?.Invoke();
    }

    /// <summary>Setup: "auto" (like the Nextcloud account) or a fixed language.</summary>
    public void SetLanguage(string choice)
    {
        Settings.Language = choice;
        SaveSettings();
        Log.Info("Setup", "Language setting: " + choice);
        UpdateLanguage();
    }

    /// <summary>
    /// The account language the server app reported (whoami; null = not set in Nextcloud). Not called for older server
    /// apps that do not report it - then the last known value stays.
    /// </summary>
    public void NoteAccountLanguage(string? code)
    {
        if (code == Settings.AccountLanguage)
        {
            return;
        }
        Settings.AccountLanguage = code;
        try
        {
            SaveSettings();
            Log.Info("App", "Nextcloud account language: " + (code ?? "not set"));
        }
        // Called while a page loads (overview, token check) - a settings file that cannot be written must
        // not end there in the general error dialog; the language applies until the app ends
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("App", "Nextcloud account language " + (code ?? "not set") + " not saved (applies until the app ends)", e);
        }
        UpdateLanguage();
    }

    /// <summary>What the server app last said about the account's PCs (whoami); null = not asked yet in this session.</summary>
    public ServerIdentity? Identity { get; internal set; }

    /// <summary>The order of the review page's option "all analysed files" (<see cref="ReviewScope.Shuffled"/>): new with
    /// every program start, the same while it runs (tests: a fixed one).</summary>
    internal ulong ReviewSeed { get; set; } = (ulong)Random.Shared.NextInt64();

    /// <summary>The client a full run talks to the server with (tests: a made-up server).</summary>
    internal Func<Uri, string, ServerClient> NewServerClient { get; set; } = (url, token) => new ServerClient(url, token);

    /// <summary>Where new sessions read the graphics cards (tests: made-up cards, never this PC's).</summary>
    internal static Func<IReadOnlyList<GpuInfo>> DefaultReadGpus { get; set; } = HardwareCheck.ReadGpus;

    /// <summary>The graphics cards (tests put in their own).</summary>
    internal Func<IReadOnlyList<GpuInfo>> ReadGpus { get; set; } = DefaultReadGpus;

    /// <summary>The kind of drive a folder lies on (tests put in their own).</summary>
    internal Func<string, ModelsPlace> PlaceOf { get; set; } = HardwareCheck.PlaceOf;

    /// <summary>
    /// How the configured models fit this PC's largest graphics card (from the registry, without Ollama); null without
    /// settings. Free space, commit limit and the place of the models are read by the setup assistant only.
    /// </summary>
    internal HardwareReport? CardReport() =>
        Context?.Config.Ollama is not { } o ? null
            : HardwareCheck.Evaluate(ReadGpus(), HardwareCheck.TotalRam(), null, [], Situation.NeedOf(o.ProposeModel, o.VerifyModel));

    /// <summary>The other PCs of the account changed (asked again, or accepted for this PC).</summary>
    public event Action? OtherPcsChanged;

    /// <summary>
    /// Takes the account's PCs from a whoami answer: names this PC on the server while its token has no name (the
    /// Windows computer name; a name the user gave in the Nextcloud settings stays) and remembers the other PCs for
    /// <see cref="UnacceptedOtherPcs"/>. Failures to name it are only logged - the next whoami tries again.
    /// </summary>
    public async Task NoteDevicesAsync(ServerClient client, ServerIdentity me, CancellationToken ct = default)
    {
        if (me.KnowsDevices && me.This is { Name: null })
        {
            var name = DeviceName.ThisPc();
            try
            {
                var stored = await client.NameDeviceAsync(name, ct);
                me = me with { This = me.This with { Name = stored } };
                Log.Info("App", $"This PC is named '{stored}' on the Nextcloud server");
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException or TaskCanceledException)
            {
                Log.Warn("App", $"This PC could not be named on the Nextcloud server: {e.Message}");
            }
        }
        Identity = me;
        OtherPcsChanged?.Invoke();
    }

    /// <summary>
    /// Other PCs of the account that uploaded AI data and that the user has not accepted for this PC: while there are
    /// any, a full run asks first and the background does not start (two analysing PCs remove each other's AI tags).
    /// </summary>
    public IReadOnlyList<ServerDevice> UnacceptedOtherPcs =>
        Identity is { } me && Context is { } ctx ? OtherPcs.Unconfirmed(me, ctx.Account.Url, Settings.AcceptedOtherPcs) : [];

    /// <summary>"Analyse on this PC anyway": accepts the other PCs shown now for this PC (stored per PC).</summary>
    public void AcceptOtherPcs()
    {
        if (Identity is not { } me || Context is not { } ctx || UnacceptedOtherPcs is not { Count: > 0 } others)
        {
            return;
        }
        Settings.AcceptedOtherPcs = OtherPcs.Accept(Settings.AcceptedOtherPcs, ctx.Account.Url, me.User, others);
        try
        {
            SaveSettings();
            Log.Info("App", $"Analysing on this PC although other PCs uploaded AI tags: {string.Join(", ", others.Select(o => o.Name ?? $"#{o.Id}"))}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Error("App", "Acceptance of the other PCs not saved (applies until the app ends)", e);
        }
        OtherPcsChanged?.Invoke();
    }

    /// <summary>The acceptable error rate in effect (config.json → analysis.maxErrorPercent); 2 % without a config.</summary>
    public ErrorLimit ErrorLimit => Context?.Config.Analysis.ErrorLimit ?? ErrorLimit.Default;

    /// <summary>An error rate as shown in this mode (precise in the developer mode), rounded away from the limit in effect
    /// (see <see cref="ReviewStats.FormatRate"/>).</summary>
    public string Rate(double rate) => ReviewStats.FormatRate(rate, precise: false, ErrorLimit);

    public bool StartedAutomatically { get; }

    /// <summary>The Windows vault; tests put a vault in memory here (never the user's real tokens).</summary>
    public TokenVault Vault { get; internal set; } = new(new WindowsCredentialStore());

    /// <summary>Where settings, vocabulary, local data and models are (see <see cref="AppLocations"/>).</summary>
    public AppLocations Locations { get; private set; } = AppLocations.Resolve(AppContext.BaseDirectory);

    public AppContextInfo? Context { get; private set; }

    /// <summary>Why <see cref="Context"/> is missing (shown in the window), or null.</summary>
    public string? Problem { get; private set; }

    /// <summary><see cref="Problem"/> is that the Nextcloud client has no account (not installed or never signed in).</summary>
    public bool NoAccount { get; private set; }

    /// <summary>Starts and stops the local Ollama (tests put in one with a made-up Ollama).</summary>
    public OllamaLauncher? Ollama { get; internal set; }

    /// <summary>What the last check found (<see cref="EnsureOllamaAsync"/>); null until the check at the app start is done.</summary>
    public OllamaStart? OllamaState { get; set; }

    /// <summary>Where ollama.exe is (tests put in a made-up path).</summary>
    internal Func<string?> FindOllama { get; set; } = OllamaLauncher.FindExecutable;

    /// <summary>Reads Ollama's digests of the installed models at a host (tests put in their own - their Ollama is made up).</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>> ReadModelDigests { get; set; } = async (host, ct) =>
    {
        using var client = new OllamaClient(host);
        return await client.ListModelDigestsAsync(ct).ConfigureAwait(false);
    };

    /// <summary>
    /// The version of the Ollama that answers (setup page, card "Updates"; null: none answers or no configuration); tests
    /// put a made-up one here.
    /// </summary>
    internal Func<Task<Version?>> ReadOllamaVersion { get; set; }

    /// <summary>Expert mode: the local models that understand images; tests put a made-up list here.</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> ListVisionModels { get; set; } = async (host, ct) =>
    {
        using var client = new OllamaClient(host);
        return await client.ListVisionModelsAsync(ct).ConfigureAwait(false);
    };

    /// <summary>Makes the reader of the PC's situation for each new session; the test projects put in one that reads nothing.</summary>
    internal static Func<ISystemSignals> CreateSignals { get; set; } = () => new WindowsSignals();

    /// <summary>What else runs on the PC (graphics card, working memory), read before and during runs.</summary>
    internal ISystemSignals Signals { get; set; } = CreateSignals();

    /// <summary>The waits between situation checks (tests: none).</summary>
    internal Func<TimeSpan, CancellationToken, Task> SituationDelay { get; set; } = Task.Delay;

    /// <summary>How each new session reads the models Ollama holds; the test projects put in one that asks no Ollama.</summary>
    internal static Func<string, CancellationToken, Task<IReadOnlyList<string>>> DefaultLoadedModels { get; set; } = async (host, ct) =>
    {
        using var client = new OllamaClient(host);
        return await client.LoadedModelsAsync(ct).ConfigureAwait(false);
    };

    /// <summary>How each new session reads the models installed in Ollama; the test projects put in one that asks no Ollama.</summary>
    internal static Func<string, CancellationToken, Task<IReadOnlyList<string>>> DefaultInstalledModels { get; set; } = async (host, ct) =>
    {
        using var client = new OllamaClient(host);
        return await client.ListModelsAsync(ct).ConfigureAwait(false);
    };

    /// <summary>The models installed in Ollama at a host (tests put in their own).</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> ReadInstalledModels { get; set; } = DefaultInstalledModels;

    /// <summary>The models Ollama holds in memory at a host (tests put in their own).</summary>
    internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> ReadLoadedModels { get; set; } = DefaultLoadedModels;

    /// <summary>Makes the Ollama client of a run (tests put in one that talks to a made-up Ollama).</summary>
    internal Func<string, OllamaClient> NewOllamaClient { get; set; } = host => new OllamaClient(host);

    /// <summary>Finds the model processes whose Ollama is gone; the test projects put in one that finds none.</summary>
    internal static Func<IReadOnlySet<int>> FindLeftovers { get; set; } = () => ModelProcesses.Orphans(ModelProcesses.Snapshot());

    /// <summary>
    /// Before a run: ends the model processes the app's own Ollama left behind (they would hold graphics memory until the
    /// app quits) and logs the others, which stay - another Ollama's or another program's (their memory counts as theirs).
    /// </summary>
    internal async Task EndLeftoversAsync()
    {
        var orphans = FindLeftovers();
        if (orphans.Count == 0)
        {
            return;
        }
        var launcher = Ollama;
        var r = launcher is null ? new LeftoverResult([], [.. orphans]) : await Task.Run(() => launcher.EndLeftovers(orphans)).ConfigureAwait(true);
        if (r.Ended.Count > 0)
        {
            Log.Info("Analysis", $"Ended {r.Ended.Count} left-over model process(es) of the app's Ollama (pid {string.Join(", ", r.Ended)})");
        }
        if (r.NotOurs.Count > 0)
        {
            Log.Warn("Analysis", $"Left-over model process(es) of another Ollama or program, not ended: pid {string.Join(", ", r.NotOurs)} - their graphics memory counts as other programs'");
        }
        var failed = orphans.Count - r.Ended.Count - r.NotOurs.Count;
        if (failed > 0)
        {
            Log.Warn("Analysis", $"{failed} left-over model process(es) of the app's Ollama could not be ended");
        }
    }

    /// <summary>Longest wait for Ollama's list of loaded models; without an answer the check goes on without it.</summary>
    internal static readonly TimeSpan LoadedModelsTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The guard of a run with the models of <paramref name="o"/>: models Ollama holds besides them count as another
    /// program's; when Ollama does not answer in time, the check goes on without them. Their working memory is guessed
    /// until the run measures it.
    /// </summary>
    internal SituationGuard GuardFor(OllamaSettings o) =>
        new(Signals, Situation.NeedOf(o.ProposeModel, o.VerifyModel), async ct =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(LoadedModelsTimeout);
            try
            {
                return Situation.OtherModels(await ReadLoadedModels(o.Host, limit.Token).ConfigureAwait(false), o.ProposeModel, o.VerifyModel);
            }
            catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !ct.IsCancellationRequested)
            {
                return [];
            }
        })
        {
            Delay = SituationDelay,
            Memory = () => ModelMemory.Of([o.ProposeModel, o.VerifyModel]),
        };

    /// <summary>
    /// Reads the digests from Ollama, keeps them in settings.json and in
    /// <see cref="Context"/> (so the pages and the next run use the same pipeline version) and logs a change of the
    /// models - a new pipeline: every file is analysed again and the sample has to be reviewed before anything is
    /// uploaded. Returns the configured models (a model Ollama does not have: digest unknown); null without a
    /// configuration. Throws what asking Ollama throws (<see cref="HttpRequestException"/>, <see cref="TaskCanceledException"/>).
    /// UI thread.
    /// </summary>
    public async Task<ModelIdentity?> ReadModelsAsync(CancellationToken ct)
    {
        if (Context is not { } ctx)
        {
            return null;
        }
        var digests = await ReadModelDigests(ctx.Config.Ollama.Host, ct);
        ctx = Context ?? ctx; // reloaded meanwhile (settings saved): its configuration counts
        var before = ctx.Models;
        var beforeVersion = ctx.PipelineVersion;
        var read = new Dictionary<string, string>(digests, StringComparer.Ordinal);
        if (!(read.Count == Settings.ModelDigests.Count && read.All(d => Settings.ModelDigests.TryGetValue(d.Key, out var v) && v == d.Value)))
        {
            Settings.ModelDigests = read;
            SaveSettings();
        }
        Context = ctx with { ModelDigests = new Dictionary<string, string>(read, StringComparer.Ordinal) };
        var models = Context.Models;
        if (models != before && before.Known)
        {
            Log.Warn("Ollama", $"Models changed: {before.Describe()} -> {models.Describe()}; pipeline {beforeVersion} -> {Context.PipelineVersion} " +
                               "(every file is analysed again; the sample has to be reviewed before anything is uploaded)");
        }
        return models;
    }

    /// <summary>
    /// <see cref="ReadModelsAsync"/> for the pages after the Ollama check at the app start: a failure is only logged
    /// (the pages keep the digests last read; a run reads them again and refuses to start without them).
    /// </summary>
    public async Task TryReadModelsAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ReadModelsAsync(cts.Token);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            Log.Warn("Ollama", $"Model digests not read: {e.Message}");
        }
    }

    /// <summary>
    /// Whether the Windows account or the machine limits the prompt cache of an Ollama started
    /// elsewhere (<see cref="OllamaMemory"/>). Tests put in their own - they never read the developer's account.
    /// </summary>
    internal Func<bool> OllamaMemoryLimited { get; set; } = () => OllamaMemory.AccountLimits();

    /// <summary>Sets that limit for the Windows account. Tests put in their own - they never change the real account.</summary>
    internal Action SetOllamaMemoryLimit { get; set; } = () => OllamaMemory.SetForAccount();

    /// <summary>
    /// When "Limit memory" set the limit in this session; null if it did not. An Ollama that was running then keeps its old
    /// environment until it restarts, so the overview says so as long as it runs.
    /// </summary>
    public DateTime? OllamaMemorySetAt { get; set; }

    /// <summary>The overview logged once that an Ollama started elsewhere runs without the limit.</summary>
    internal bool OllamaMemoryHintLogged { get; set; }

    /// <summary>Start times (local) of the running "ollama" processes - the server; Ollama's own app is "ollama app". Tests put in their own.</summary>
    internal Func<IReadOnlyList<DateTime>> OllamaServerStarts { get; set; } = ReadOllamaServerStarts;

    private static List<DateTime> ReadOllamaServerStarts()
    {
        var starts = new List<DateTime>();
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("ollama"))
        {
            using (p)
            {
                try
                {
                    starts.Add(p.StartTime);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // ended meanwhile, or another account's process: not readable
                }
            }
        }
        return starts;
    }

    private Task<OllamaStart?>? _ollamaCheck;

    /// <summary>
    /// Asks Ollama whether it answers and starts it if not; logs what happened and stores it in <see cref="OllamaState"/>.
    /// At the app start and before every run: Ollama may have ended since the
    /// app started - a crash, the user ended Ollama's own app, an update, "move models" - and the state of the app start
    /// is no proof that it answers now. Calls that overlap share one check, so only one "ollama serve" is started. Null
    /// without a configuration. UI thread.
    /// </summary>
    public Task<OllamaStart?> EnsureOllamaAsync(bool beforeRun)
    {
        if (_ollamaCheck is { IsCompleted: false } going)
        {
            return going;
        }
        _ollamaCheck = CheckOllamaAsync(beforeRun);
        return _ollamaCheck;
    }

    private async Task<OllamaStart?> CheckOllamaAsync(bool beforeRun)
    {
        if (Ollama is not { } launcher)
        {
            return null;
        }
        var before = OllamaState;
        var exe = FindOllama();
        try
        {
            OllamaState = await launcher.EnsureRunningAsync(exe);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            OllamaState = OllamaStart.Failed;
            Log.Error("Ollama", $"Start failed: {exe}", ex);
            return OllamaState;
        }
        var run = beforeRun ? " (before a run)" : "";
        switch (OllamaState)
        {
            case OllamaStart.AlreadyRunning:
                if (!beforeRun)
                {
                    Log.Info("Ollama", "Already running");
                }
                else if (before is not (OllamaStart.AlreadyRunning or OllamaStart.Started))
                {
                    Log.Info("Ollama", "Answers again (before a run)");
                }
                NoteForeignVariables(launcher);
                break;
            case OllamaStart.Started:
                if (beforeRun)
                {
                    Log.Warn("Ollama", $"Did not answer before a run - started again: {exe}");
                }
                else
                {
                    Log.Info("Ollama", $"Started: {exe}");
                }
                OllamaForeignVariables = [];
                if (launcher.ResetVariables.Count > 0)
                {
                    Log.Info("Ollama", "Runs with Ollama's defaults instead of the Windows variables " + string.Join(", ", launcher.ResetVariables));
                }
                if (!launcher.Bind)
                {
                    Log.Info("Ollama", "Not bound to Media Tagger (setting) - keeps running after exit");
                }
                else if (launcher.EndsOnCrash)
                {
                    Log.Info("Ollama", "Bound to the lifetime of Media Tagger (ends also on a crash)");
                }
                else
                {
                    Log.Warn("Ollama", "Not bound to Media Tagger - Ollama might keep running after a crash: " + launcher.JobError);
                }
                break;
            case OllamaStart.NotInstalled:
                Log.Warn("Ollama", "Not found (user installation, PATH)" + run);
                break;
            default:
                Log.Error("Ollama", $"Start failed or no answer within {OllamaLauncher.StartupTimeout.TotalSeconds:0} s{run}: {exe}");
                break;
        }
        return OllamaState;
    }

    /// <summary>
    /// Windows variables that change how Ollama works for the analysis (<see cref="OllamaVariables"/>) while an Ollama started
    /// elsewhere answers - the app cannot change them; empty when the app's own Ollama answers or none is set.
    /// </summary>
    public IReadOnlyList<string> OllamaForeignVariables { get; internal set; } = [];

    /// <summary>How each new session reads the Windows variables for Ollama; the test projects put in one that reads none.</summary>
    internal static Func<IReadOnlyList<string>> DefaultOllamaVariables { get; set; } = () => OllamaVariables.Configured();

    /// <summary>Reads the Windows variables an Ollama started elsewhere may have (tests put in their own).</summary>
    internal Func<IReadOnlyList<string>> ReadOllamaVariables { get; set; } = DefaultOllamaVariables;

    private string _foreignVariablesLogged = "";

    // another Ollama answers: name what of the account's variables it may run with (once per change)
    private void NoteForeignVariables(OllamaLauncher launcher)
    {
        OllamaForeignVariables = launcher.StartedByUs ? [] : ReadOllamaVariables();
        var line = string.Join(", ", OllamaForeignVariables);
        if (line.Length > 0 && line != _foreignVariablesLogged)
        {
            Log.Warn("Ollama", "Started elsewhere, with Windows variables that change how it works for the analysis (the app cannot change them): " + line);
        }
        _foreignVariablesLogged = line;
    }

    /// <summary>An analysis run is going (moving places is refused meanwhile).</summary>
    public bool RunActive { get; set; }

    /// <summary>What the last update check of this session found (null: none ran yet).</summary>
    public UpdateResult? UpdateFindings { get; private set; }

    /// <summary>Raised when <see cref="UpdateFindings"/> changed (overview banner, setup page).</summary>
    public event Action? UpdatesChanged;

    public void SetUpdateFindings(UpdateResult result)
    {
        UpdateFindings = result;
        UpdatesChanged?.Invoke();
    }

    /// <summary>
    /// Ollama was installed or updated: an Ollama update found before is done - in this session and in the result kept in
    /// settings.json (otherwise the next start would check again for it).
    /// </summary>
    public void NoteOllamaChanged()
    {
        if (UpdateFindings is { } u)
        {
            SetUpdateFindings(u with
            {
                Found = [.. u.Found.Where(f => f.Product != Updates.OllamaProduct)],
                Statuses = u.Statuses?.Select(s => s.Product == Updates.OllamaProduct && s.State == UpdateState.Newer ? s with { State = UpdateState.UpToDate } : s).ToList(),
            });
        }
        var changed = false;
        foreach (var s in Settings.LastUpdateStatus.Where(s => s?.Product == Updates.OllamaProduct && s.State == nameof(UpdateState.Newer)))
        {
            s.State = nameof(UpdateState.UpToDate);
            changed = true;
        }
        if (changed)
        {
            try
            {
                SaveSettings();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Updates", "Result of the check not saved: " + e.Message);
            }
        }
    }

    /// <summary>The step the setup assistant shows; kept across a window rebuild (language change).</summary>
    public int WizardStep { get; set; }

    /// <summary>The page the setup assistant sent the user to - "folders" (step "Folders") or "setup" (the storage
    /// locations, step "AI &amp; hardware"): only that page offers the way back; null = none.</summary>
    public string? WizardReturn { get; set; }

    /// <summary>The tab the settings page shows (SetupPage.TabGeneral …); kept until the program ends.</summary>
    public string SetupTab { get; set; } = "general";

    public void Reload()
    {
        Locations = AppLocations.Resolve(AppContext.BaseDirectory);
        Context = null;
        Problem = null;
        NoAccount = false;
        try
        {
            // first start (or a new settings folder): the shipped default settings and vocabulary
            foreach (var created in Locations.EnsureConfig(AnalysisSettings.TagLanguageFor(L10n.Current)))
            {
                Log.Info("Config", "Default created: " + created);
            }
            // The digests last read from Ollama on this PC (the pages' pipeline version; a run reads them fresh)
            Context = AppContextInfo.Load(Locations) with { ModelDigests = new Dictionary<string, string>(Settings.ModelDigests, StringComparer.Ordinal) };
        }
        catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // the window shows a translated text, the details go to the log (no English exception texts)
            NoAccount = !SyncFolders.HasAccount(MedientaggerPaths.NextcloudCfg);
            Problem = NoAccount ? Strings.Session_NoAccount : Strings.Session_ConfigInvalid;
            Log.Error("Config", "Configuration invalid: " + e.Message);
        }
        if (Problem is null && Context is not null)
        {
            // Only whether a token is stored (never the value): makes a vanished token traceable in the log
            // (a stored token once disappeared between two sessions without the app deleting it).
            try
            {
                Log.Info("App", $"Token in the Windows vault for {Context.Account.Url.Host}: {(Vault.Load(Context.Account.Url) is null ? "none" : "present")}");
            }
            catch (Exception e) when (e is CredentialException or System.ComponentModel.Win32Exception)
            {
                Log.Warn("App", "Token in the Windows vault not readable: " + e.Message);
            }
        }
        if (Ollama is null && Context is not null)
        {
            Ollama = new OllamaLauncher(Context.Config.Ollama.Host) { Bind = Settings.BindOllama, ModelsDir = Locations.ModelsDir };
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        Connections.End(); // a check still waiting would log "does not answer" once its Ollama is stopped below
        Background.Dispose();
        // a run first: stopping the Ollama it talks to would otherwise end it as "Ollama does not answer" (an ERROR in
        // the log at every quit during a run)
        Runs.Pause();
        Ollama?.Dispose();
        (Signals as IDisposable)?.Dispose();
    }
}

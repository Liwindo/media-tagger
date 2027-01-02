using System.Globalization;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

public enum RunKind
{
    /// <summary>The trial sample (nothing is uploaded).</summary>
    Trial,

    /// <summary>The full run, started by hand on the analysis page.</summary>
    Full,

    /// <summary>The full run without a click (new photos / continuing, see <see cref="BackgroundScheduler"/>).</summary>
    Background,

    /// <summary>
    /// Only the sentences of files whose tags are current (e.g. after the update that brought the sentence), started by
    /// hand on the analysis page: like the full run (release, uploads), but open files keep waiting for it.
    /// </summary>
    Descriptions,
}

/// <summary>
/// How a run ended (shown on the analysis page, used by the background scheduler). <see cref="UploadPending"/>: files whose
/// tags could not be uploaded (the next comparison with the server catches them up).
/// </summary>
public sealed record RunOutcome(RunKind Kind, string Text, RunSummary? Summary, bool Paused, LocalText? PauseReason, int UploadPending = 0)
{
    /// <summary>A background run paused because other programs need the PC (<see cref="Situation"/>).</summary>
    public bool HeldBySituation { get; init; }
}

/// <summary>A file a run finished: its tags, or why it was skipped or failed (<paramref name="Detail"/>); <paramref name="Trial"/>:
/// by a trial run.</summary>
public sealed record RecentFile(string Path, FileStatus Status, IReadOnlyList<string> Tags, string? Detail, bool Trial)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>The full run as the catalog has it: files of the selection, how many wait for it, whether it may start.</summary>
public sealed record FullRunState(int Total, int Open, bool Possible);

/// <summary>
/// The one analysis run at a time - started from the analysis page or by the background scheduler. Keeps Windows from
/// going to standby while it runs, uploads during full runs, frees the GPU afterwards. Must be used
/// on the UI thread (events are raised there).
/// </summary>
public sealed class RunController(AppSession session)
{
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _segment; // the models' work between two waits
    private LocalText? _pauseReason;
    private LocalText? _holdReason;
    private LocalText? _holdHelp;
    private int _backToBoth; // 1: both models fit again, loaded from the next file on (set by the watch, taken by the run)

    public bool IsRunning => _cts is not null;

    /// <summary>Another action that changes tags on the server is going (see <see cref="TryReserve"/>), or null.</summary>
    public LocalText? Reserved { get; private set; }

    /// <summary>A run or a reservation: nothing else that changes the server may start.</summary>
    public bool IsBusy => IsRunning || Reserved is not null;

    /// <summary>Why an action cannot start now: another action holds the run control ("Please wait – …") or a run is going ("pause first").</summary>
    public string BusyText => Reserved is { } other ? "✗ " + L10n.Format(Strings.Common_PleaseWait, other.Ui) : Strings.Settings_NotWhileRunning;

    /// <summary>
    /// Keeps runs (also the background) away while <paramref name="what"/> changes tags on the server ("Tags hochladen",
    /// "Alle KI-Tags entfernen") or what a run works with (folder selection, sample, settings, term list, models) - two
    /// writers would disagree. Null when busy; dispose the result when done. UI thread only.
    /// </summary>
    public IDisposable? TryReserve(LocalText what)
    {
        if (IsBusy)
        {
            return null;
        }
        Reserved = what;
        session.RunActive = true;
        return new Reservation(this);
    }

    private void Release()
    {
        Reserved = null;
        session.RunActive = false;
    }

    private sealed class Reservation(RunController owner) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (!_released)
            {
                _released = true;
                owner.Release();
            }
        }
    }

    /// <summary>A pause was requested; the run stops (a file being analysed is dropped and analysed again later).</summary>
    public bool IsPausing => _cts?.IsCancellationRequested == true;

    public RunKind? Kind { get; private set; }

    /// <summary>The latest progress of the run going (null without a run): for a page or the side bar built meanwhile.</summary>
    public AnalysisProgress? Last { get; private set; }

    private readonly List<RecentFile> _recent = [];

    /// <summary>The files the runs of this session finished last, newest first (at most <see cref="RecentCount"/>).</summary>
    public IReadOnlyList<RecentFile> Recent => _recent;

    public const int RecentCount = 4;

    /// <summary>The full run as last read (null: not read yet); <see cref="OpenAtStart"/> is its open files when a run began.</summary>
    public FullRunState? Full { get; private set; }

    /// <summary>Open files of the full run when the run going began (null: unknown).</summary>
    public int? OpenAtStart { get; private set; }

    /// <summary><see cref="Full"/> changed.</summary>
    public event Action? FullChanged;

    /// <summary>A page that read the full run hands its state over (the side bar shows it).</summary>
    public void NoteFull(FullRunState state)
    {
        if (Full == state)
        {
            return;
        }
        Full = state;
        FullChanged?.Invoke();
    }

    private int _fullReads;

    /// <summary>
    /// Reads the full run from the catalog (files, open, may it start) without changing anything; nothing while a run
    /// goes (its progress tells more). UI thread.
    /// </summary>
    public async Task RefreshFullAsync()
    {
        if (IsRunning || session.Context is not { } ctx)
        {
            return;
        }
        var read = ++_fullReads;
        try
        {
            var pipe = ctx.CreatePipeline();
            var limit = session.ErrorLimit;
            var state = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var files = InSelection(c, ctx.Config);
                return new FullRunState(files.Count, c.NeedingAnalysis(files, pipe.Version).Count, TagUploader.RunLock(c, limit, pipe.Version) is null);
            });
            if (read == _fullReads && !IsRunning)
            {
                NoteFull(state);
            }
        }
        catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException
                                      or System.Text.Json.JsonException)
        {
            session.Log.Warn("Analysis", "State of the full run not readable: " + e.Message);
        }
    }

    /// <summary>
    /// How far the run going is (<paramref name="kind"/>, its latest progress <paramref name="last"/>): a run of the full
    /// kind counts the analysed files of the selection - those analysed before it began plus those it tagged (a sentence
    /// alone opens or closes no file); other runs count their own steps.
    /// </summary>
    public static (int Done, int Total) ShareOf(RunKind kind, AnalysisProgress? last, FullRunState? full, int? openAtStart) =>
        kind is RunKind.Full or RunKind.Background && full is { Total: > 0 } f && openAtStart is { } open
            ? (Math.Clamp(f.Total - open + (last?.Tagged ?? 0), 0, f.Total), f.Total)
            : (last?.Done ?? 0, last?.Total ?? 0);

    /// <summary>Keeps the progress and the file it finished (if any) for later readers.</summary>
    private void Note(AnalysisProgress p)
    {
        Last = p;
        if (p is { LastFile: { } path, LastStatus: { } status } && (_recent.Count == 0 || _recent[0].Path != path))
        {
            Remember(new RecentFile(path, status, p.LastTags ?? [], p.LastDetail, Kind == RunKind.Trial));
        }
    }

    /// <summary>A file a run finished leads the session's recent files.</summary>
    internal void Remember(RecentFile file)
    {
        _recent.Insert(0, file);
        if (_recent.Count > RecentCount)
        {
            _recent.RemoveAt(_recent.Count - 1);
        }
    }

    public event Action<RunKind>? Started;

    public event Action<string>? Status;

    public event Action<AnalysisProgress>? Progress;

    public event Action<RunOutcome>? Finished;

    /// <summary>Stops at once (the request to Ollama is cancelled); <paramref name="reason"/> is logged and shown ("PC wird benutzt").</summary>
    public void Pause(LocalText? reason = null)
    {
        _pauseReason = reason;
        _cts?.Cancel();
    }

    /// <summary>Why the run waits (<see cref="Strings.Run_Waiting"/>), or null while it works or is not running.</summary>
    public LocalText? Waiting { get; private set; }

    /// <summary>The status shown while the run waits (<see cref="WaitingText"/>) - for a page opened during the wait.</summary>
    public string? WaitingStatus { get; private set; }

    /// <summary>
    /// What a run measured about this PC, for the page "Analysis": Ollama holding the models on the processor (kept until a
    /// load lies in graphics memory again) and slow loading (kept until a run loads fast again).
    /// </summary>
    internal static void RememberMeasured(AppSession session, bool? onProcessor, double? secondsPerGb, AppLog log)
    {
        if (onProcessor == true)
        {
            log.Warn("Analysis", "Ollama holds the models on the processor (no graphics memory after loading)");
        }
        if (secondsPerGb is { } s)
        {
            log.Info("Analysis", string.Create(CultureInfo.InvariantCulture, $"Model loads: median {s:0.0} s per GB"));
        }
        if (!session.Settings.Remember(onProcessor, secondsPerGb))
        {
            return;
        }
        try
        {
            session.SaveSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warn("Analysis", "What the run measured about the PC was not saved: " + e.Message);
        }
    }

    /// <summary>
    /// The help for a stop whose cause can lie in the PC (<see cref="AnalysisRunner.StopReason.WithHelp"/>), from what the
    /// run knows when it stops: Ollama on the processor - the graphics driver; other programs hold graphics memory (the
    /// models work one at a time for them) or much working memory - null, the stop's own help names them; a card below the
    /// minimum requirement - that the analysis is not tested on it; otherwise restart the PC and report it if it comes back.
    /// </summary>
    internal static LocalText? StopHelp(Assessment verdict, SystemSnapshot snapshot, bool? onProcessor, HardwareReport? card)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (onProcessor == true)
        {
            return LocalText.Of(nameof(Strings.Run_AbortProcessorHelp));
        }
        if (Situation.OneAtATime(verdict) is not null || snapshot.RamAvailable < Situation.NamedRamBelow)
        {
            return null;
        }
        return card is { Rating: HardwareRating.BelowMinimum } hw
            ? LocalText.Of(nameof(Strings.Run_AbortBelowMinimumHelp), HardwareTexts.MinimumGb(hw))
            : LocalText.Of(nameof(Strings.Run_AbortRestartHelp));
    }

    /// <summary>
    /// While the models of the run work one at a time: that they do and why (<see cref="Situation.OneAtATime"/>), for the
    /// status line; null while both work, while it waits or when no run goes.
    /// </summary>
    public LocalText? OneAtATime { get; private set; }

    /// <summary>
    /// The run holds and waits (a run by hand before standby): the request in progress is dropped like at a pause, the
    /// models are unloaded, and the run goes on by itself once the situation checks are good again. A background run
    /// pauses instead (its start conditions start it again). <paramref name="help"/>: when it goes on, for the status.
    /// </summary>
    public void Hold(LocalText reason, LocalText? help = null)
    {
        if (_cts is null)
        {
            return;
        }
        if (Kind == RunKind.Background)
        {
            Pause(reason);
            return;
        }
        _holdReason = reason;
        _holdHelp = help;
        _segment?.Cancel();
    }

    /// <summary>
    /// The status of a run that waits: the cause; then when it goes on and how the waiting ends (the button of the run);
    /// further help in paragraphs of its own (one paragraph per line).
    /// </summary>
    internal static string WaitingText(LocalText why, LocalText? help, RunKind kind)
    {
        ArgumentNullException.ThrowIfNull(why);
        var end = kind == RunKind.Trial ? Strings.Run_WaitingEndCancel : Strings.Run_WaitingEndPause;
        var more = help?.Ui.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
        return string.Join("\n", [L10n.Format(Strings.Run_Waiting, why.Ui), more.Length > 0 ? more[0] + " " + end : end, .. more.Skip(1)]);
    }

    /// <summary>A text of the run, in the background with its prefix.</summary>
    internal static string BackgroundText(string text, RunKind kind) => kind == RunKind.Background ? L10n.Format(Strings.Run_InBackground, text) : text;

    /// <summary>
    /// The status of a run the system stopped: its reason (one paragraph per line), then what was uploaded before as a
    /// paragraph of its own, so that no paragraph grows past the length of one.
    /// </summary>
    internal static string StoppedText(string reason, RunKind kind, string uploaded = "") =>
        "✗ " + BackgroundText(reason, kind) + (uploaded.Trim() is { Length: > 0 } up ? "\n" + up : "");

    /// <summary>What reading the models' digests throws when Ollama does not answer as it should (the run stops as for a gone Ollama).</summary>
    private static bool DigestsNotRead(Exception ex) => ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException;

    /// <summary>Checks that need no dialog. Returns why the run cannot start, or null.</summary>
    public string? CannotStart(RunKind kind, out AppContextInfo? ctx, out Vocabulary? vocab, out string? token)
    {
        ctx = session.Context;
        vocab = null;
        token = null;
        if (ctx is null)
        {
            return session.Problem ?? Strings.Common_NoConfig;
        }
        if (IsRunning)
        {
            return Strings.Run_AlreadyRunning;
        }
        if (Reserved is { } other)
        {
            return L10n.Format(Strings.Common_PleaseWait, other.Ui);
        }
        if (session.OllamaState is null)
        {
            return Strings.Run_OllamaStarting; // the check at the app start is still going
        }
        // a failed start at the app start is no reason to refuse: the run asks Ollama again and starts it (RunAsync)
        try
        {
            vocab = ctx.LoadVocabulary();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or System.Text.Json.JsonException)
        {
            session.Log.Error("Analysis", "Vocabulary not readable", ex);
            return ErrorText.Line(ex, Strings.Run_VocabularyUnreadable);
        }
        if (kind != RunKind.Trial)
        {
            try
            {
                token = session.Vault.Load(ctx.Account.Url);
            }
            catch (CredentialException ex)
            {
                session.Log.Error("Analysis", "Stored token not readable", ex);
            }
            if (token is null)
            {
                return Strings.Run_NoToken;
            }
        }
        return null;
    }

    /// <summary>
    /// Runs <paramref name="kind"/> (after <see cref="CannotStart"/> returned null). <paramref name="catchUp"/>: compare the
    /// already analysed files with the server first (a full run started by hand always does; the background once per
    /// session - otherwise it would ask the server about every file every time). <paramref name="reason"/>: why the
    /// background started (for the log).
    /// </summary>
    public async Task<RunOutcome> RunAsync(RunKind kind, AppContextInfo ctx, Vocabulary vocab, string? token, bool catchUp = true, LocalText? reason = null)
    {
        if (IsBusy)
        {
            throw new InvalidOperationException("a run or a reservation is already going");
        }
        var cts = new CancellationTokenSource();
        _cts = cts;
        _pauseReason = null;
        _holdReason = null;
        _holdHelp = null;
        Waiting = null;
        WaitingStatus = null;
        OneAtATime = null;
        Kind = kind;
        Last = null;
        OpenAtStart = kind == RunKind.Trial ? null : Full?.Open;
        session.RunActive = true;
        using var awake = new StayAwake(); // UI thread: created and disposed here
        Started?.Invoke(kind);
        var full = kind != RunKind.Trial;
        var log = session.Log;
        var pipeline = ctx.CreatePipeline(vocab);
        var limit = ctx.Config.Analysis.ErrorLimit; // the run keeps the limit it started with
        var o = ctx.Config.Ollama;
        using var client = session.NewOllamaClient(o.Host);
        ServerClient? server = null;
        RunUploader? uploader = null;
        var ollamaAnswered = false;
        RunOutcome outcome;
        try
        {
            outcome = await BodyAsync();
        }
        catch (UploadLockedException locked)
        {
            // the release check at the start (TagUploader.ReleaseForRun) - the log says why
            log.Warn("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} not started: {locked.Text.English}");
            outcome = new RunOutcome(kind, "✗ " + locked.Text.Ui, null, false, null);
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ConfigException)
        {
            log.Error("Analysis", "Run stopped", ex);
            outcome = new RunOutcome(kind, ErrorText.Line(ex, Strings.Run_Stopped), null, false, null);
        }
        // anything else still ends the run in an orderly way: Finished is raised (the background scheduler then rests
        // instead of retrying every minute, the window leaves the running state)
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.Error("Analysis", "Run stopped (unexpected error)", ex);
            outcome = new RunOutcome(kind, Strings.Run_Stopped, null, false, null);
        }
        finally
        {
            server?.Dispose();
            // Free the GPU right away (a run keeps the models loaded between files) - not when Ollama never answered.
            if (ollamaAnswered)
            {
                await UnloadAsync();
            }
            cts.Dispose();
            _cts = null;
            _segment = null;
            Waiting = null;
            WaitingStatus = null;
            OneAtATime = null;
            Kind = null;
            Last = null;
            OpenAtStart = null;
            session.RunActive = false;
        }
        Finished?.Invoke(outcome);
        _ = RefreshFullAsync(); // what the run left open
        return outcome;

        async Task UnloadAsync()
        {
            foreach (var m in new[] { o.ProposeModel, o.VerifyModel })
            {
                try
                {
                    await client.UnloadAsync(m);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    log.Warn("Analysis", $"Model {m} could not be unloaded: {ex.Message}");
                }
            }
        }

        async Task<RunOutcome> BodyAsync()
        {
            // Ollama may have ended since the app start (crash, Ollama's own
            // app ended, an update, "move models") - ask it before every run and start it if it does not answer.
            Status?.Invoke(Strings.Run_CheckingOllama);
            OllamaStart? ollama;
            try
            {
                ollama = await session.EnsureOllamaAsync(beforeRun: true).WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                // paused while Ollama was being started (the start goes on and is used by the next run)
                if (_pauseReason is not null)
                {
                    log.Info("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} paused ({_pauseReason.English}) while Ollama was being started");
                }
                return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
            }
            if (ollama is not (OllamaStart.AlreadyRunning or OllamaStart.Started))
            {
                return new RunOutcome(kind, Strings.Run_OllamaDown, null, false, null);
            }
            ollamaAnswered = true;
            // The models of this run, read fresh - another digest under the
            // same name is another model, so another pipeline (analyse again; the release needs a sample of it, part 1)
            ModelIdentity? models;
            try
            {
                models = await session.ReadModelsAsync(cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (_pauseReason is not null)
                {
                    log.Info("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} paused ({_pauseReason.English}) while the models were read");
                }
                return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
            }
            catch (Exception ex) when (DigestsNotRead(ex))
            {
                log.Warn("Analysis", $"Model digests not read - run not started: {ex.Message}");
                return new RunOutcome(kind, Strings.Run_OllamaDown, null, false, null);
            }
            if (models is null || !models.Known)
            {
                var missing = string.Join(", ", models?.Unknown ?? [o.ProposeModel, o.VerifyModel]);
                log.Warn("Analysis", $"Run not started: Ollama does not have {missing}");
                return new RunOutcome(kind, StoppedText(L10n.Format(Strings.Run_ModelsMissing, missing), kind), null, false, null);
            }
            ctx = ctx with { ModelDigests = session.Context?.ModelDigests ?? ctx.ModelDigests };
            pipeline = ctx.CreatePipeline(vocab);
            // the sentence per file: a step of its own after the tags, with the same models and language
            var description = ctx.CreateDescription(vocab);
            log.Info("Analysis", $"Models: {models.Describe()} - pipeline {pipeline.Version}");
            IReadOnlyList<CatalogFile> files;
            if (full)
            {
                server = session.NewServerClient(ctx.Account.Url, token!);
                // Another PC of the account analysing too: the two would remove each other's AI tags. Asked fresh before
                // every full run (whoami); a PC the user accepted for this PC does not stop it (OtherPcs).
                try
                {
                    var me = await server.WhoAmIAsync(cts.Token);
                    await session.NoteDevicesAsync(server, me, cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
                }
                catch (Exception ex) when (ex is ServerApiException or HttpRequestException or TaskCanceledException)
                {
                    log.Warn("Analysis", $"Other PCs of the account not checked: {ex.Message}");
                }
                if (session.UnacceptedOtherPcs is { Count: > 0 } others)
                {
                    log.Warn("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} not started: other PCs of this account uploaded AI tags ({OtherPcs.ForLog(others)})");
                    return new RunOutcome(kind, L10n.Format(Strings.Run_OtherPc, OtherPcs.Describe(others)), null, false, null);
                }
                Status?.Invoke(Strings.Folders_Reading);
                await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    // the measured error rate releases the run (and its uploads); recorded, so that a later analysis of
                    // a sample file with the same pipeline (newly approved names) does not revoke it in the middle of the run
                    TagUploader.ReleaseForRun(c, limit, pipeline.Version, DateTimeOffset.UtcNow);
                    ctx.ScanSelection(c, DateTimeOffset.UtcNow);
                });
                var srv = server;
                var runCt = cts.Token;
                // Renamed or moved files keep their analysis (asks the server only when there are candidates)
                await Task.Run(async () =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    await MovedFiles.RelinkAsync(c, srv, DateTimeOffset.UtcNow, log, runCt);
                });
                List<long> doneIds;
                int open, describeOnly, inSelectionCount = 0;
                (files, doneIds, open, describeOnly) = await Task.Run(() =>
                {
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    var inSelection = InSelection(c, ctx.Config);
                    inSelectionCount = inSelection.Count;
                    // catch-up only for current analyses; outdated ones are uploaded after their new analysis in this run
                    var current = catchUp ? RunUploader.CatchUpFiles(c, inSelection, pipeline, DateTimeOffset.UtcNow, log).ToList() : [];
                    var sentenceOnly = DescriptionOnly(c, inSelection, pipeline.Version, description?.Version);
                    var needing = c.NeedingAnalysis(inSelection, pipeline.Version).Count;
                    // "only the descriptions": the run gets just these files, the open ones wait for the full run
                    return (kind == RunKind.Descriptions ? sentenceOnly : inSelection, current, needing, sentenceOnly.Count);
                });
                if (kind == RunKind.Background && open == 0 && describeOnly == 0 && !catchUp)
                {
                    return new RunOutcome(kind, Strings.Run_NothingNew, null, false, null);
                }
                uploader = ctx.CreateRunUploader(MedientaggerPaths.Database, server, log, limit, description?.Version);
                if (doneIds.Count > 0)
                {
                    Status?.Invoke(Strings.Run_CatchUp);
                    var catchUpUploader = uploader;
                    await Task.Run(() => catchUpUploader.UploadAsync(doneIds));
                }
                log.Info("Analysis", kind == RunKind.Descriptions
                    ? $"Descriptions only: {describeOnly} files with current tags get their sentence; {open} open files wait for the full run"
                    : $"{(kind == RunKind.Background ? $"Background run ({reason?.English ?? "without a click"})" : "Full run")}: " +
                      $"{inSelectionCount} files in the selected folders, {open} open" + (describeOnly > 0 ? $", {describeOnly} only the description" : ""));
            }
            else
            {
                // A sample reviewed with other models never releases these
                // ones - analysing it again would only cost time; the page offers "New sample" instead
                var version = pipeline.Version;
                if (await Task.Run(() =>
                    {
                        using var c = Catalog.Open(MedientaggerPaths.Database);
                        return TagUploader.NeedsFreshSample(c, version);
                    }))
                {
                    log.Warn("Analysis", "Trial run not started: the sample was reviewed with other AI models - a new sample is needed");
                    return new RunOutcome(kind, Strings.Analysis_FreshSample, null, false, null);
                }
                files = await TrialFilesAsync(ctx);
            }
            if (files.Count == 0)
            {
                return new RunOutcome(kind, kind == RunKind.Descriptions ? Strings.Run_NoDescriptions : full ? Strings.Run_NoFilesFull
                    : Strings.Run_NoFilesTrial, null, false, null);
            }
            // Text in the image is read by the local verify model (measured: far better than Windows OCR).
            var up = uploader;
            using var gate = new ModelGate(client, [o.ProposeModel, o.VerifyModel]) { RamAvailable = () => session.Signals.RamAvailable() };
            var backend = new OllamaVisionBackend(client, o.ProposeModel, o.VerifyModel, gate);
            var runner = new AnalysisRunner(ctx.Account, pipeline, backend, log, MedientaggerPaths.Database)
            {
                TextReader = backend.TextReader(pipeline.Vocabulary.Language),
                Description = description,
                Describer = backend,
                OnBatch = up is null ? null : batch => up.UploadAsync(batch.Select(f => f.Id)), // full run: upload continuously
                Files = ctx.Config.Files,
                BeforeFile = () =>
                {
                    if (Interlocked.Exchange(ref _backToBoth, 0) == 1)
                    {
                        gate.OneAtATime = false;
                    }
                },
            };
            var ct = cts.Token;
            var guard = session.GuardFor(o);
            guard.Memory = gate.Memory;
            ModelMode? mode = null; // how the models work in this part
            await session.EndLeftoversAsync();
            SituationReading reading;
            try
            {
                reading = await guard.CheckAsync(ct);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
            }
            log.Info("Analysis", "Situation at the start: " + Situation.Describe(reading.Snapshot));
            var held = reading.Verdict.Go ? null : reading;
            RunSummary? summary = null;
            var heldBySituation = false;
            // The models work in parts: a part ends when the situation holds the run (other programs need the graphics
            // card or the memory, standby); a run by hand then waits with the models unloaded and goes on by itself, a
            // background run pauses. What is done stays done - the next part takes the files still open.
            while (true)
            {
                if (held is not null || _holdReason is not null)
                {
                    var why = held?.Verdict.Text ?? _holdReason!;
                    var help = held is not null ? held.Verdict.Help : _holdHelp;
                    var situation = Situation.Describe((held ?? reading).Snapshot);
                    if (kind == RunKind.Background)
                    {
                        _pauseReason = why;
                        heldBySituation = held is not null;
                        log.Info("Analysis", $"Background run paused ({why.English}): {situation}");
                        if (summary is null)
                        {
                            return new RunOutcome(kind, PausedText(0), null, true, why) { HeldBySituation = heldBySituation };
                        }
                        summary = summary with { Cancelled = true, AbortReason = null, Systemic = false };
                        break;
                    }
                    log.Info("Analysis", $"Run waits ({why.English}): {situation}");
                    _holdReason = null;
                    ShowWaiting(why, help);
                    try
                    {
                        reading = await guard.WaitAsync(ShowWaiting, ct);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        Waiting = null;
                        WaitingStatus = null;
                        log.Info("Analysis", $"Run paused{(_pauseReason is null ? "" : $" ({_pauseReason.English})")} while waiting");
                        if (summary is null)
                        {
                            return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
                        }
                        summary = summary with { Cancelled = true, AbortReason = null, Systemic = false };
                        break;
                    }
                    Waiting = null;
                    WaitingStatus = null;
                    held = null;
                    _holdReason = null; // a standby while waiting: the checks after it decided
                    log.Info("Analysis", "Run continues: " + Situation.Describe(reading.Snapshot));
                    Status?.Invoke(Strings.Analysis_Starting);
                    // Ollama may have ended while the run waited (an update, the user ended its app): asked again and
                    // started if needed, as before every run
                    OllamaStart? again;
                    try
                    {
                        again = await session.EnsureOllamaAsync(beforeRun: true).WaitAsync(ct);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        if (summary is null)
                        {
                            return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
                        }
                        summary = summary with { Cancelled = true, AbortReason = null, Systemic = false };
                        break;
                    }
                    if (again is not (OllamaStart.AlreadyRunning or OllamaStart.Started))
                    {
                        log.Warn("Analysis", "Ollama does not answer after the wait - run stopped");
                        if (summary is null)
                        {
                            return new RunOutcome(kind, Strings.Run_OllamaDown, null, false, null);
                        }
                        summary = summary with { Cancelled = false, AbortReason = AnalysisRunner.StopReason.OllamaGone().Ui, Systemic = true };
                        break;
                    }
                    // A model replaced under the same name while the run waited (an update, a new download) is another
                    // model: the files must not go on under the pipeline and release read at the start of the run
                    ModelIdentity? now;
                    try
                    {
                        now = await session.ReadModelsAsync(ct);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        if (summary is null)
                        {
                            return new RunOutcome(kind, PausedText(0), null, true, _pauseReason);
                        }
                        summary = summary with { Cancelled = true, AbortReason = null, Systemic = false };
                        break;
                    }
                    catch (Exception ex) when (DigestsNotRead(ex))
                    {
                        log.Warn("Analysis", $"Model digests not read after the wait - run stopped: {ex.Message}");
                        if (summary is null)
                        {
                            return new RunOutcome(kind, Strings.Run_OllamaDown, null, false, null);
                        }
                        summary = summary with { Cancelled = false, AbortReason = AnalysisRunner.StopReason.OllamaGone().Ui, Systemic = true };
                        break;
                    }
                    if (now != models)
                    {
                        log.Warn("Analysis", $"Run stopped: the models changed while the run waited ({models.Describe()} -> {now?.Describe() ?? "none"}); " +
                                             $"pipeline {pipeline.Version} is not used further");
                        var stop = now is { Known: false } ? L10n.Format(Strings.Run_ModelsMissing, string.Join(", ", now.Unknown)) : Strings.Run_AbortModelsChanged;
                        if (summary is null)
                        {
                            return new RunOutcome(kind, StoppedText(stop, kind), null, false, null);
                        }
                        summary = summary with { Cancelled = false, AbortReason = stop, Systemic = false };
                        break;
                    }
                }
                // the models work as the last check found
                if (reading.Verdict.Mode != mode)
                {
                    log.Info("Analysis", ModeLine(reading.Verdict, ""));
                }
                mode = reading.Verdict.Mode;
                Interlocked.Exchange(ref _backToBoth, 0);
                gate.OneAtATime = mode == ModelMode.OneAtATime;
                OneAtATime = Situation.OneAtATime(reading.Verdict);
                var part = await PartAsync(reading.Snapshot);
                summary = Merge(summary, part);
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                if (part.Cancelled && (held is not null || _holdReason is not null))
                {
                    await UnloadAsync(); // the card is free while the run waits
                    continue;
                }
                if (part.AbortReason is not null && part.Systemic)
                {
                    // stopped by the system (time limits, Ollama's errors): when the situation explains it, wait instead
                    SituationReading after;
                    try
                    {
                        after = await guard.CheckAsync(reading.Snapshot, mode ?? ModelMode.Both, ct);
                    }
                    catch (OperationCanceledException) when (cts.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!after.Verdict.Go)
                    {
                        log.Warn("Analysis", $"The stop is explained by the situation ({after.Verdict.Text.English}) - the run holds instead");
                        held = after;
                        summary = summary with { AbortReason = null, Systemic = false };
                        await UnloadAsync();
                        continue;
                    }
                    var onProcessor = gate.OnProcessor() ?? (session.Settings.OllamaOnProcessor ? true : null);
                    if (StopHelp(after.Verdict, after.Snapshot, onProcessor, session.CardReport()) is { } help
                        && AnalysisRunner.StopReason.WithHelp(part.AbortReason, help) is { } stop)
                    {
                        log.Info("Analysis", "Help for the stop: " + help.English);
                        summary = summary with { AbortReason = stop.Ui };
                    }
                }
                break;
            }
            if (client.Stats.Summary(OllamaClient.ContextTokens) is { } answers)
            {
                // load times and answer times for the diagnosis of slow runs
                log.Info("Analysis", answers + (gate.SwitchSummary() is { } switches ? "; " + switches : ""));
            }
            RememberMeasured(session, gate.OnProcessor(), gate.SecondsPerGb(), log);
            var uploaded = up is null ? "" : UploadedText(up.AddedAi, up.AddedManual, up.Removed, up.Descriptions, up.Pending, up.NotOnServer);
            var described = summary.Described > 0 ? L10n.Format(Strings.Run_Described, Descriptions(summary.Described)) : "";
            var took = Duration(summary.Elapsed);
            var text = summary.AbortReason is { } abort ? StoppedText(abort, kind, uploaded)
                : summary.Cancelled ? PausedText(kind == RunKind.Descriptions ? summary.Described : summary.Analyzed)
                : kind == RunKind.Descriptions ? L10n.Format(Strings.Run_DoneDescriptions, Descriptions(summary.Described), summary.Errors, took)
                : full ? Bg(L10n.Format(Strings.Run_DoneFull, summary.Analyzed, summary.Skipped, summary.Errors, took) + described)
                : L10n.Format(Strings.Run_DoneTrial, summary.Analyzed, summary.Skipped, summary.Errors, took, described);
            if (summary.Cancelled && _pauseReason is not null)
            {
                log.Info("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} paused ({_pauseReason.English}) after " +
                    (kind == RunKind.Descriptions ? $"{summary.Described} descriptions" : $"{summary.Analyzed} files"));
            }
            return new RunOutcome(kind, summary.AbortReason is null ? text + uploaded : text, summary, summary.Cancelled, _pauseReason, up?.Pending ?? 0)
            {
                HeldBySituation = heldBySituation,
            };

            // One part of the models' work, watched: holds after the situation stayed bad for a few readings; changes to one
            // model at a time at once, back to both at the next file
            async Task<RunSummary> PartAsync(SystemSnapshot start)
            {
                using var segment = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _segment = segment;
                try
                {
                    var before = summary;
                    // created on the UI thread; the counts go on from the parts before
                    var progress = new Progress<AnalysisProgress>(p =>
                    {
                        var all = Continued(p, before);
                        Note(all);
                        Progress?.Invoke(all);
                    });
                    var work = Task.Run(() => runner.RunAsync(files, progress, segment.Token));
                    Task<SituationReading> watch;
                    while (true)
                    {
                        watch = guard.WatchAsync(start, mode ?? ModelMode.Both, segment.Token);
                        if (await Task.WhenAny(work, watch) == work || !watch.IsCompletedSuccessfully)
                        {
                            break;
                        }
                        var r = await watch;
                        if (!r.Verdict.Go)
                        {
                            held = r;
                            await segment.CancelAsync();
                            break;
                        }
                        mode = r.Verdict.Mode;
                        if (mode == ModelMode.OneAtATime)
                        {
                            Interlocked.Exchange(ref _backToBoth, 0);
                            gate.OneAtATime = true; // the next request unloads the other model
                            OneAtATime = Situation.OneAtATime(r.Verdict);
                            log.Info("Analysis", ModeLine(r.Verdict, " from now on") + ": " + Situation.Describe(r.Snapshot));
                        }
                        else
                        {
                            Interlocked.Exchange(ref _backToBoth, 1);
                            OneAtATime = null;
                            log.Info("Analysis", "Both models fit again - both loaded from the next file: " + Situation.Describe(r.Snapshot));
                        }
                    }
                    var result = await work;
                    await segment.CancelAsync();
                    try
                    {
                        await watch;
                    }
                    catch (OperationCanceledException)
                    {
                        // ended with the part
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        log.Warn("Analysis", $"Situation not watched in this part: {ex.GetType().Name}: {ex.Message}");
                    }
                    return result;
                }
                finally
                {
                    _segment = null; // never a disposed one for Hold
                }
            }

            static string ModeLine(Assessment a, string when) => a.Mode == ModelMode.OneAtATime
                ? $"The models work one at a time{when} ({a.Text.English})"
                : $"The models work both loaded{when}";

            void ShowWaiting(LocalText why, LocalText? help)
            {
                OneAtATime = null;
                Waiting = why;
                WaitingStatus = WaitingText(why, help, kind);
                Status?.Invoke(WaitingStatus);
            }
        }

        string Bg(string s) => BackgroundText(s, kind);

        string PausedText(int analyzed) => Paused(kind, analyzed, _pauseReason, session.Settings.Mode != NewPhotosMode.Manual);
    }

    private static string Descriptions(int n) => L10n.Plural(n, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other);

    /// <summary>How long a run took, for its end text: all hours (a full run can take days), then minutes and seconds.</summary>
    internal static string Duration(TimeSpan took) =>
        ((int)took.TotalHours).ToString(CultureInfo.InvariantCulture) + took.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// What a run uploaded, for its end text below the run's own line: the counts, then files whose upload waits, then files
    /// the Nextcloud client has not uploaded yet - one paragraph each, so that none grows past the length of one.
    /// </summary>
    internal static string UploadedText(int addedAi, int addedManual, int removed, int descriptions, int pending, int notOnServer) =>
        "\n" + L10n.Format(Strings.Run_Uploaded, L10n.Plural(addedAi, Strings.Common_AiTags_One, Strings.Common_AiTags_Other),
            L10n.Plural(addedManual, Strings.Common_ManualTags_One, Strings.Common_ManualTags_Other), removed)
        + (descriptions > 0 ? L10n.Format(Strings.Run_DescriptionsUploaded, Descriptions(descriptions)) : "")
        + (pending > 0 ? "\n" + L10n.Plural(pending, Strings.Run_UploadPending_One, Strings.Run_UploadPending_Other) : "")
        + (notOnServer > 0 ? "\n" + L10n.Plural(notOnServer, Strings.Run_NotSyncedYet_One, Strings.Run_NotSyncedYet_Other) : "");

    /// <summary>
    /// The status of a paused full run or a cancelled trial run after <paramref name="analyzed"/> files, of "only the
    /// descriptions" after <paramref name="analyzed"/> sentences. A paused background run goes on by itself at its next
    /// start (<paramref name="backgroundGoesOn"/>: new photos are not analysed only by hand); every other one by hand.
    /// </summary>
    internal static string Paused(RunKind kind, int analyzed, LocalText? reason, bool backgroundGoesOn)
    {
        if (kind == RunKind.Descriptions)
        {
            return L10n.Format(Strings.Run_PausedDescriptions, Descriptions(analyzed));
        }
        var fileCount = L10n.Plural(analyzed, Strings.Common_Files_One, Strings.Common_Files_Other);
        if (kind == RunKind.Trial)
        {
            return L10n.Format(Strings.Run_CancelledTrial, fileCount);
        }
        var text = kind == RunKind.Background && backgroundGoesOn ? Strings.Run_PausedBackground : Strings.Run_PausedFull;
        return BackgroundText(L10n.Format(text, fileCount, reason is null ? "" : $" ({reason.Ui})"), kind);
    }

    /// <summary>The counts of a run in parts: the files of the parts before plus this one's.</summary>
    internal static RunSummary Merge(RunSummary? before, RunSummary part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return before is null ? part
            : new RunSummary(before.Total, before.Analyzed + part.Analyzed, before.Skipped + part.Skipped, before.Errors + part.Errors,
                part.Cancelled, part.AbortReason, before.Elapsed + part.Elapsed)
            {
                Described = before.Described + part.Described,
                Systemic = part.Systemic,
            };
    }

    /// <summary>
    /// The progress of a later part as one run: the files the parts before have done (the open files then minus those
    /// still open now) and their counts come first.
    /// </summary>
    internal static AnalysisProgress Continued(AnalysisProgress p, RunSummary? before)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (before is null)
        {
            return p;
        }
        var done = Math.Max(0, before.Total - p.Total);
        return p with
        {
            Done = p.Done + done,
            Total = p.Total + done,
            Tagged = p.Tagged + before.Analyzed,
            Skipped = p.Skipped + before.Skipped,
            Errors = p.Errors + before.Errors,
            Elapsed = p.Elapsed + before.Elapsed,
        };
    }

    /// <summary>
    /// The catalog files a full run works on, folder by folder: inside the selected folders (minus
    /// exclusions), of a format switched on, within its size limit, RAW only after its own review
    /// (<see cref="FileFilter"/>).
    /// </summary>
    public static List<CatalogFile> InSelection(Catalog c, AppConfig cfg) => FileSelection.Of(c.Files(), cfg, FileSelection.FilterFor(c, cfg));

    /// <summary>
    /// The files of <paramref name="inSelection"/> whose tags are current and that miss only their sentence (of
    /// <paramref name="descriptionVersion"/>; a sentence left out after its failed attempts does not count): the work of
    /// <see cref="RunKind.Descriptions"/>, in the order of the selection.
    /// </summary>
    public static List<CatalogFile> DescriptionOnly(Catalog c, IReadOnlyList<CatalogFile> inSelection, string pipelineVersion, SentenceVersion? descriptionVersion)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (descriptionVersion is null)
        {
            return []; // descriptions switched off
        }
        var needing = c.NeedingAnalysis(inSelection, pipelineVersion).Select(f => f.Id).ToHashSet();
        return [.. c.NeedingDescription(inSelection, descriptionVersion).Where(f => !needing.Contains(f.Id))];
    }

    private static async Task<IReadOnlyList<CatalogFile>> TrialFilesAsync(AppContextInfo ctx) => await Task.Run(() =>
    {
        using var c = Catalog.Open(MedientaggerPaths.Database);
        if (!c.HasTrial())
        {
            ctx.ScanSelection(c, DateTimeOffset.UtcNow); // the sample comes from the selected folders - read them in first
        }
        return c.TrialSample(ctx.Config.Sample, FileSelection.FilterFor(c, ctx.Config).Allows, DateTimeOffset.UtcNow);
    });
}

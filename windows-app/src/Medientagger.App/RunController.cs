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
public sealed record RunOutcome(RunKind Kind, string Text, RunSummary? Summary, bool Paused, LocalText? PauseReason, int UploadPending = 0);

/// <summary>
/// The one analysis run at a time - started from the analysis page or by the background scheduler. Keeps Windows from
/// going to standby while it runs, uploads during full runs, frees the GPU afterwards. Must be used
/// on the UI thread (events are raised there).
/// </summary>
public sealed class RunController(AppSession session)
{
    private CancellationTokenSource? _cts;
    private LocalText? _pauseReason;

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
        Kind = kind;
        session.RunActive = true;
        using var awake = new StayAwake(); // UI thread: created and disposed here
        Started?.Invoke(kind);
        var full = kind != RunKind.Trial;
        var log = session.Log;
        var pipeline = ctx.CreatePipeline(vocab);
        var limit = ctx.Config.Analysis.ErrorLimit; // the run keeps the limit it started with
        var o = ctx.Config.Ollama;
        using var client = new OllamaClient(o.Host);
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
            foreach (var m in ollamaAnswered ? new[] { o.ProposeModel, o.VerifyModel } : [])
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
            cts.Dispose();
            _cts = null;
            Kind = null;
            session.RunActive = false;
        }
        Finished?.Invoke(outcome);
        return outcome;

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
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
            {
                log.Warn("Analysis", $"Model digests not read - run not started: {ex.Message}");
                return new RunOutcome(kind, Strings.Run_OllamaDown, null, false, null);
            }
            if (models is null || !models.Known)
            {
                var missing = string.Join(", ", models?.Unknown ?? [o.ProposeModel, o.VerifyModel]);
                log.Warn("Analysis", $"Run not started: Ollama does not have {missing}");
                return new RunOutcome(kind, L10n.Format(Strings.Run_ModelsMissing, missing), null, false, null);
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
                    var sentenceOnly = DescriptionOnly(c, inSelection, pipeline.Version, description.Version);
                    var needing = c.NeedingAnalysis(inSelection, pipeline.Version).Count;
                    // "only the descriptions": the run gets just these files, the open ones wait for the full run
                    return (kind == RunKind.Descriptions ? sentenceOnly : inSelection, current, needing, sentenceOnly.Count);
                });
                if (kind == RunKind.Background && open == 0 && describeOnly == 0 && !catchUp)
                {
                    return new RunOutcome(kind, Strings.Run_NothingNew, null, false, null);
                }
                uploader = new RunUploader(MedientaggerPaths.Database, server, log, limit, description.Version);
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
            var backend = new OllamaVisionBackend(client, o.ProposeModel, o.VerifyModel);
            var runner = new AnalysisRunner(ctx.Account, pipeline, backend, log, MedientaggerPaths.Database)
            {
                TextReader = VisionTextReader.For(client, o.VerifyModel, pipeline.Vocabulary.Language),
                Description = description,
                Describer = backend,
                OnBatch = up is null ? null : batch => up.UploadAsync(batch.Select(f => f.Id)), // full run: upload continuously
                Files = ctx.Config.Files,
            };
            var progress = new Progress<AnalysisProgress>(p => Progress?.Invoke(p)); // created on the UI thread
            var ct = cts.Token;
            var summary = await Task.Run(() => runner.RunAsync(files, progress, ct));
            var uploaded = up is null ? "" : " " + L10n.Format(Strings.Run_Uploaded, L10n.Plural(up.AddedAi, Strings.Common_AiTags_One, Strings.Common_AiTags_Other),
                    L10n.Plural(up.AddedManual, Strings.Common_ManualTags_One, Strings.Common_ManualTags_Other), up.Removed)
                + (up.Descriptions > 0 ? L10n.Format(Strings.Run_DescriptionsUploaded, Descriptions(up.Descriptions)) : "")
                + (up.Pending > 0 ? " " + L10n.Plural(up.Pending, Strings.Run_UploadPending_One, Strings.Run_UploadPending_Other) : "")
                + (up.NotOnServer > 0 ? " " + L10n.Plural(up.NotOnServer, Strings.Run_NotSyncedYet_One, Strings.Run_NotSyncedYet_Other) : "");
            var described = summary.Described > 0 ? L10n.Format(Strings.Run_Described, Descriptions(summary.Described)) : "";
            var text = summary.AbortReason is { } abort ? "✗ " + Bg(abort)
                : summary.Cancelled ? PausedText(kind == RunKind.Descriptions ? summary.Described : summary.Analyzed)
                : kind == RunKind.Descriptions ? L10n.Format(Strings.Run_DoneDescriptions, Descriptions(summary.Described), summary.Errors,
                    summary.Elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture))
                : full ? Bg(L10n.Format(Strings.Run_DoneFull, summary.Analyzed, summary.Skipped, summary.Errors, summary.Elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)) + described)
                : L10n.Format(Strings.Run_DoneTrial, summary.Analyzed, summary.Skipped, summary.Errors, summary.Elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture), described);
            if (summary.Cancelled && _pauseReason is not null)
            {
                log.Info("Analysis", $"{(kind == RunKind.Background ? "Background run" : "Run")} paused ({_pauseReason.English}) after " +
                    (kind == RunKind.Descriptions ? $"{summary.Described} descriptions" : $"{summary.Analyzed} files"));
            }
            return new RunOutcome(kind, text + uploaded, summary, summary.Cancelled, _pauseReason, up?.Pending ?? 0);
        }

        string Bg(string s) => kind == RunKind.Background ? L10n.Format(Strings.Run_InBackground, s) : s;

        static string Descriptions(int n) => L10n.Plural(n, Strings.Common_Descriptions_One, Strings.Common_Descriptions_Other);

        // a paused full run / a cancelled trial run after <analyzed> files; "only the descriptions" after <analyzed> sentences
        string PausedText(int analyzed)
        {
            if (kind == RunKind.Descriptions)
            {
                return L10n.Format(Strings.Run_PausedDescriptions, Descriptions(analyzed));
            }
            var fileCount = L10n.Plural(analyzed, Strings.Common_Files_One, Strings.Common_Files_Other);
            return full ? Bg(L10n.Format(Strings.Run_PausedFull, fileCount, _pauseReason is null ? "" : $" ({_pauseReason.Ui})"))
                : L10n.Format(Strings.Run_CancelledTrial, fileCount);
        }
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
    public static List<CatalogFile> DescriptionOnly(Catalog c, IReadOnlyList<CatalogFile> inSelection, string pipelineVersion, string descriptionVersion)
    {
        ArgumentNullException.ThrowIfNull(c);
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

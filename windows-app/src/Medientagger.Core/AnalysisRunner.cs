using System.Diagnostics;
using System.Globalization;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

public sealed record AnalysisProgress(int Done, int Total, int Tagged, int Skipped, int Errors, string? Current, string? LastFile,
    IReadOnlyList<string>? LastTags, TimeSpan Elapsed)
{
    /// <summary>How <see cref="LastFile"/> came out: analysed (its tags in <see cref="LastTags"/>), skipped or failed.</summary>
    public FileStatus? LastStatus { get; init; }

    /// <summary>Why <see cref="LastFile"/> was skipped or failed (null when it was analysed).</summary>
    public string? LastDetail { get; init; }
}

public sealed record RunSummary(int Total, int Analyzed, int Skipped, int Errors, bool Cancelled, string? AbortReason, TimeSpan Elapsed)
{
    /// <summary>Files that got a new description in this run (with or without a new tag analysis).</summary>
    public int Described { get; init; }

    /// <summary>The system stopped the run (Ollama, time limits, the test image) - not a decision that waits for the user.</summary>
    public bool Systemic { get; init; }
}

/// <summary>
/// Analyses a list of catalog files: prepare frames (read-only, re-encoded without metadata) -> <see cref="TagPipeline"/>
/// -> store the result locally. Idempotent and resumable: files already analysed with the current pipeline are skipped.
/// A failure counts against a file only once it is shown to be the file's own: another file succeeds after it, or the
/// cross-check succeeds - the failing steps for a built-in test image (<see cref="ProbeImage"/>). Failures of the system
/// (Ollama gone, too slow, its errors, a request too long for the context, anything the test image fails on too) stop the
/// run without counting against any file. Nothing is uploaded here.
/// </summary>
public sealed class AnalysisRunner(NextcloudAccount account, TagPipeline pipeline, IVisionBackend backend, AppLog log, string databasePath)
{
    public const int MinImageEdge = 256;
    public const int VideoFrameCount = 3;

    /// <summary>Failures in a row that are not yet shown to be the files' own, after which the cross-check decides.</summary>
    public const int MaxConsecutiveModelErrors = 3;

    private sealed record PendingFailure(CatalogFile File, bool Description, Exception Error);

    /// <summary>
    /// What the user reads when the system (not a file) stops a run: what happened, what helps, and that no file was
    /// charged a failed attempt for it - one paragraph each (the log gets them in one line).
    /// </summary>
    public static class StopReason
    {
        public static LocalText OllamaGone() => Of(LocalText.Of(nameof(Strings.Run_AbortOllamaGone)), nameof(Strings.Run_AbortOllamaGoneHelp));

        public static LocalText TooSlow() => Of(TooSlowWhat(), nameof(Strings.Run_AbortTooSlowHelp));

        public static LocalText LoadTooSlow() => Of(LoadTooSlowWhat(), nameof(Strings.Run_AbortLoadTooSlowHelp));

        public static LocalText OllamaError() => Of(LocalText.Of(nameof(Strings.Run_AbortOllamaError)), nameof(Strings.Run_AbortOllamaErrorHelp));

        public static LocalText Unload() =>
            Of(LocalText.Of(nameof(Strings.Run_AbortUnload), (int)ModelGate.UnloadWait.TotalSeconds), nameof(Strings.Run_AbortRestartHelp));

        public static LocalText Context() => Of(LocalText.Of(nameof(Strings.Run_AbortContext)), nameof(Strings.Run_AbortContextHelp));

        public static LocalText Systemic() => Of(SystemicWhat(), nameof(Strings.Run_AbortSystemicHelp));

        /// <summary>
        /// A stop whose cause can lie in the PC - a time limit, or the test image failing too - with <paramref name="help"/>
        /// in place of its own help; null for every other <paramref name="reason"/> (<see cref="LocalText.Ui"/> of a stop
        /// reason): those keep theirs.
        /// </summary>
        public static LocalText? WithHelp(string reason, LocalText help)
        {
            ArgumentNullException.ThrowIfNull(help);
            (LocalText What, LocalText Own)[] fromThePc =
            [
                (TooSlowWhat(), TooSlow()),
                (LoadTooSlowWhat(), LoadTooSlow()),
                (SystemicWhat(), Systemic()),
            ];
            return fromThePc.FirstOrDefault(s => s.Own.Ui == reason) is { What: { } what } ? Of(what, help) : null;
        }

        private static LocalText TooSlowWhat() => LocalText.Of(nameof(Strings.Run_AbortTooSlow), (int)OllamaClient.RequestTimeout.TotalSeconds);

        private static LocalText LoadTooSlowWhat() => LocalText.Of(nameof(Strings.Run_AbortLoadTooSlow), (int)OllamaClient.LoadTimeout.TotalMinutes);

        private static LocalText SystemicWhat() => LocalText.Of(nameof(Strings.Run_AbortSystemic));

        private static LocalText Of(LocalText what, string help) => Of(what, LocalText.Of(help));

        private static LocalText Of(LocalText what, LocalText help)
        {
            LocalText[] parts = [what, help, LocalText.Of(nameof(Strings.Run_AbortNotCounted))];
            return new(string.Join("\n", parts.Select(p => p.Ui)), string.Join(" ", parts.Select(p => p.English)));
        }
    }

    private enum Verdict
    {
        Next,
        Retry,
        Stop,
    }

    /// <summary>The size limits per kind (config.json → files). A larger file is skipped and logged -
    /// a safeguard: runs and samples leave such files out beforehand (<see cref="FileFilter"/>).</summary>
    public FileSettings Files { get; init; } = FileSettings.Default;

    /// <summary>Reads the text in every file's images (local vision model, <see cref="VisionTextReader"/>); null = no text.</summary>
    public ITextReader? TextReader { get; init; }

    /// <summary>
    /// Called with the files analysed since the last call - after every <see cref="BatchSize"/> analysed files and once
    /// at the end (also when the run is cancelled or aborted). Full run: uploads them. Must handle its own errors.
    /// </summary>
    public Func<IReadOnlyList<CatalogFile>, Task>? OnBatch { get; init; }

    public int BatchSize { get; init; } = 50;

    /// <summary>
    /// The description step (one sentence per file) and the model that writes it; without both no file is described.
    /// Files whose tags are analysed but whose sentence is missing or outdated get only this step (after the files that
    /// need a tag analysis - those of the measured sample first: their review releases the sentences); a file analysed in
    /// this run gets it right after its tags. A failing sentence never undoes
    /// the tags: it is logged and tried again in the next run.
    /// </summary>
    public DescriptionStep? Description { get; init; }

    public IDescriber? Describer { get; init; }

    /// <summary>Called before the work on every file starts (on the run's thread): the place for changes between two files.</summary>
    public Action? BeforeFile { get; init; }

    public async Task<RunSummary> RunAsync(IReadOnlyList<CatalogFile> files, IProgress<AnalysisProgress>? progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var catalog = Catalog.Open(databasePath);
        // a vocabulary change since the last run queues the files it can affect (and only those)
        var change = VocabularyChanges.Apply(catalog, pipeline.Vocabulary, pipeline.Version, DateTimeOffset.UtcNow, log);
        if (change.Held)
        {
            // Terms went missing from the vocabulary file - no run until the user
            // decides on the overview; analysing with the smaller vocabulary would drop their tags file by file
            var held = LocalText.Of(nameof(Strings.Run_AbortVocabularyMissing));
            log.Warn("Analysis", $"Run not started: {change.Missing.Count} terms missing from the vocabulary file " +
                                 $"({string.Join(", ", change.Missing.Take(20))}{(change.Missing.Count > 20 ? ", …" : "")}) - waiting for the user's decision on the overview");
            return new RunSummary(0, 0, 0, 0, false, held.Ui, clock.Elapsed);
        }
        // files that failed before come last (order otherwise unchanged): a file that always fails cannot block the run;
        // after Catalog.MaxAttempts failed attempts it is left out altogether
        var open = catalog.NeedingAnalysis(files, pipeline.Version);
        var describe = Description is not null && Describer is not null;
        var tagIds = open.Select(f => f.Id).ToHashSet();
        IReadOnlyList<CatalogFile> describeOnly = describe
            ? [.. catalog.NeedingDescription(files, Description!.Version).Where(f => !tagIds.Contains(f.Id))]
            : [];
        var describeOnlyIds = describeOnly.Select(f => f.Id).ToHashSet();
        // the sentences of the measured sample first: no sentence goes up before the user has reviewed them, so the review
        // can start while the run goes on
        var sample = describeOnly.Count > 0 ? catalog.MeasuredTrialIds() : new HashSet<long>();
        IReadOnlyList<CatalogFile> todo = [.. describeOnly.Where(f => sample.Contains(f.Id)), .. open.Where(f => f.Status != FileStatus.Error),
            .. open.Where(f => f.Status == FileStatus.Error), .. describeOnly.Where(f => !sample.Contains(f.Id))];
        log.Info("Analysis", $"Run started: {todo.Count} of {files.Count} files open ({pipeline.Version})"
            + (describe ? $", {describeOnly.Count} of them only the description ({Description!.Version})" : ""));

        int done = 0, tagged = 0, skipped = 0, errors = 0, described = 0, inRow = 0;
        LocalText? abort = null;
        var cancelled = false;
        string? lastFile = null;
        IReadOnlyList<string>? lastTags = null;
        FileStatus? lastStatus = null;
        string? lastDetail = null;
        void Last(CatalogFile f, FileStatus status, IReadOnlyList<string>? tags, string? detail)
        {
            lastFile = f.RemotePath;
            lastTags = tags;
            lastStatus = status;
            lastDetail = detail;
        }
        var batch = new List<CatalogFile>();
        // failures not yet counted against their files: counted once the system is shown to work, dropped when it does not
        var pending = new List<PendingFailure>();
        async Task FlushAsync()
        {
            if (OnBatch is not null && batch.Count > 0)
            {
                var files = batch.ToList();
                batch.Clear();
                try
                {
                    await OnBatch(files).ConfigureAwait(false);
                }
                // OnBatch handles the failures it knows; anything else must neither mark files nor end the analysis -
                // the analyses are stored, the next run's catch-up uploads them
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    log.Error("Upload", $"Uploading a batch of {files.Count} files failed unexpectedly (the next run catches up)", e);
                }
            }
        }
        progress?.Report(new(0, todo.Count, 0, 0, 0, todo.Count > 0 ? todo[0].RemotePath : null, null, null, clock.Elapsed));

        // One more failed attempt at a file's sentence (for the log): tried again next run, or left out after
        // Catalog.MaxAttempts until the file changes - a sentence that always fails must not start every background run
        string Retry(CatalogFile file) =>
            catalog.MarkDescriptionFailed(file.Id, Description!.Version.Base, file.Size, file.MtimeUnixMs) is var n && n >= Catalog.MaxAttempts
                ? $"given up after {n} attempts"
                : "tried again next run";

        // The system works: the failures before were the files' own
        void CountPending()
        {
            foreach (var p in pending)
            {
                if (p.Description)
                {
                    log.Warn("Analysis", $"Description failed at {p.File.RemotePath} (tags kept, {Retry(p.File)}): {p.Error.Message}");
                    continue;
                }
                errors++;
                var model = p.Error is VisionException or TaskCanceledException;
                var failure = model ? "AI: " + p.Error.Message : $"Unexpected: {p.Error.GetType().Name}: {p.Error.Message}";
                catalog.MarkFailed(p.File.Id, failure, pipeline.Version);
                Last(p.File, FileStatus.Error, null, model ? Strings.Run_FailedAi : Strings.Run_FailedUnexpected);
                log.Error("Analysis", model ? $"AI error at {p.File.RemotePath}" : $"Unexpected error at {p.File.RemotePath}", p.Error);
            }
            pending.Clear();
            inRow = 0;
        }

        void Succeeded()
        {
            if (pending.Count > 0)
            {
                CountPending();
            }
            inRow = 0;
        }

        // The cross-check: the steps that failed (tag analysis, sentence or both), for the built-in test image - the same
        // requests and answer checks as for a file, nothing stored. (true, null) if it succeeds, else the failing request's error.
        async Task<(bool Ok, Exception? Error)> CrossCheckAsync(bool tags, bool sentence)
        {
            log.Info("Analysis", $"Cross-check with the test image ({(tags && sentence ? "tags and description" : tags ? "tags" : "description")})");
            try
            {
                IReadOnlyList<byte[]> frames = [ProbeImage.Jpeg];
                if (tags)
                {
                    await pipeline.AnalyzeAsync(frames, backend, TextReader, false, ct).ConfigureAwait(false);
                }
                if (sentence)
                {
                    await Description!.DescribeAsync(frames, DescriptionVariant.Plain, false, Describer!, ct).ConfigureAwait(false);
                }
                return (true, null);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                cancelled |= ct.IsCancellationRequested;
                return (false, e);
            }
        }

        Task<(bool Ok, Exception? Error)> CrossCheckPendingAsync() =>
            CrossCheckAsync(pending.Exists(p => !p.Description), pending.Exists(p => p.Description));

        // What the user reads when the system (not a file) failed - from the error of the request that failed last
        static LocalText Cause(Exception e) => e switch
        {
            HttpRequestException or HttpIOException => StopReason.OllamaGone(),
            TaskCanceledException => StopReason.TooSlow(),
            VisionException { Kind: VisionFailure.Context } => StopReason.Context(),
            VisionException { Kind: VisionFailure.Server } => StopReason.OllamaError(),
            ModelSwitchException { UnloadTimedOut: true } => StopReason.Unload(),
            ModelSwitchException { InnerException: TaskCanceledException } => StopReason.LoadTooSlow(),
            ModelSwitchException { InnerException: HttpRequestException or VisionException } => StopReason.OllamaError(),
            _ => StopReason.Systemic(),
        };

        // One failed attempt at a file's tags or sentence: what it means for the file and for the run
        async Task<Verdict> FailedAsync(CatalogFile file, bool sentence, Exception e, int attempt)
        {
            var where = sentence ? $"{file.RemotePath}, description" : file.RemotePath;
            // cancelled (pause, or the app quits and stops its Ollama): a cut connection is part of it, not an error
            if (ct.IsCancellationRequested && e is OperationCanceledException or HttpIOException or HttpRequestException)
            {
                cancelled = true;
                return Verdict.Stop;
            }
            switch (e)
            {
                case ImageException image when !sentence:
                    skipped++;
                    catalog.MarkFile(file.Id, FileStatus.Skipped, e.Message);
                    Last(file, FileStatus.Skipped, null, image.Text.Ui);
                    log.Warn("Analysis", $"Skipped: {file.RemotePath} - {e.Message}");
                    return Verdict.Next;
                case ImageException or IOException or UnauthorizedAccessException when sentence && e is not HttpIOException:
                    log.Warn("Analysis", $"Description skipped: {file.RemotePath} ({Retry(file)}) - {e.Message}");
                    return Verdict.Next;
                // one model at a time: loading the next one or freeing the other failed - never the file's fault, like
                // loading the models before the first file
                case ModelSwitchException:
                    abort = Cause(e);
                    log.Error("Analysis", $"Switching the AI models failed (at {where}, not counted against the file)", e);
                    return Verdict.Stop;
                // Ollama itself does not answer (stopped, crashed, ended by the program quitting): never the file's fault.
                // Before the IOException case: HttpIOException (connection cut while reading the answer) is an IOException.
                case HttpRequestException or HttpIOException:
                    abort = StopReason.OllamaGone();
                    log.Error("Analysis", $"Ollama does not answer (at {where}, not counted against the file)", e);
                    return Verdict.Stop;
                case IOException or UnauthorizedAccessException:
                    errors++;
                    catalog.MarkFailed(file.Id, e.Message, pipeline.Version);
                    Last(file, FileStatus.Error, null, Strings.Run_FailedUnreadable);
                    log.Error("Analysis", $"File not readable: {file.RemotePath}", e);
                    return Verdict.Next;
                // too long for the model: prompts and picture sizes are fixed, so it is not this file's fault
                case VisionException { Kind: VisionFailure.Context }:
                    abort = StopReason.Context();
                    log.Error("Analysis", $"Request too long for the model's context (at {where}, not counted against the file)", e);
                    return Verdict.Stop;
                // no answer in time, or an error of Ollama: the test image tells the system from the file at once
                case TaskCanceledException or VisionException { Kind: VisionFailure.Server }:
                {
                    log.Warn("Analysis", $"{(e is TaskCanceledException ? $"No answer within {OllamaClient.RequestTimeout.TotalSeconds:0} s" : e.Message)} at {where}");
                    var (ok, error) = await CrossCheckAsync(!sentence, sentence).ConfigureAwait(false);
                    if (!ok)
                    {
                        if (!cancelled)
                        {
                            abort = Cause(error!);
                            log.Error("Analysis", $"The test image failed too ({error!.Message}) - the cause is not the file", error);
                        }
                        return Verdict.Stop;
                    }
                    if (attempt == 1)
                    {
                        log.Info("Analysis", $"The test image was answered - {where} is tried once more");
                        return Verdict.Retry;
                    }
                    pending.Add(new PendingFailure(file, sentence, e));
                    CountPending(); // the system answers: what failed before and now is the files' own
                    return Verdict.Next;
                }
                // an unusable answer or an unexpected error: the file's own only once the system is shown to work
                default:
                {
                    pending.Add(new PendingFailure(file, sentence, e));
                    inRow++;
                    log.Warn("Analysis", $"Failed at {where}: {e.GetType().Name}: {e.Message} (counted once another file succeeds or the test image is answered)");
                    if (inRow < MaxConsecutiveModelErrors)
                    {
                        return Verdict.Next;
                    }
                    var (ok, error) = await CrossCheckPendingAsync().ConfigureAwait(false);
                    if (ok)
                    {
                        CountPending();
                        return Verdict.Next;
                    }
                    if (!cancelled)
                    {
                        abort = Cause(error!);
                        log.Error("Analysis", $"{inRow} failures in a row and the test image failed too ({error!.Message}) - the cause is not the files", error);
                    }
                    return Verdict.Stop;
                }
            }
        }

        // The sentence of one file whose tags are stored. No sentence is stored on failure.
        async Task DescribeAsync(CatalogFile file, IReadOnlyList<byte[]> frames, string? imageType)
        {
            var video = file.Kind == MediaKind.Video;
            var variant = Description!.VariantFor(imageType, video);
            var sw = Stopwatch.StartNew();
            var answer = await Description.DescribeCheckedAsync(frames, variant, video, Describer!, ct).ConfigureAwait(false);
            if (answer.Questions > 1)
            {
                // never the sentence or the name: the log goes into problem reports
                log.Info("Analysis", answer.LeftOut
                    ? $"Description of file {file.Id}: both answers named a name that is not allowed - no description"
                    : $"Description of file {file.Id}: the first answer named a name that is not allowed - asked again");
            }
            catalog.SaveDescription(file.Id, answer.Text, variant, imageType, Description.Version.For(variant), DateTimeOffset.UtcNow, file.Size,
                file.MtimeUnixMs, variant == DescriptionVariant.None ? null : sw.ElapsedMilliseconds);
            described++;
        }

        // One file: its tags (unless they are current), then its sentence if it is missing. True: the run ends here.
        async Task<bool> WorkOnAsync(CatalogFile file)
        {
            IReadOnlyList<byte[]>? frames = null;
            string? imageType;
            var onlySentence = describeOnlyIds.Contains(file.Id);
            if (!onlySentence)
            {
                for (var attempt = 1; ; attempt++)
                {
                    var sw = Stopwatch.StartNew();
                    try
                    {
                        frames ??= await Task.Run(() => Prepare(file, LocalPath(file)), ct).ConfigureAwait(false);
                        var result = await pipeline.AnalyzeAsync(frames, backend, TextReader, file.Kind == MediaKind.Video, ct).ConfigureAwait(false);
                        catalog.SaveAnalysis(file.Id, result, pipeline.Version, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds, file.Size, file.MtimeUnixMs,
                            pipeline.VocabularyFingerprint);
                        tagged++;
                        Last(file, FileStatus.Done, result.Tags, null);
                        imageType = result.ImageType;
                        batch.Add(file);
                        Succeeded();
                        break;
                    }
                    // a database problem or running out of memory still stops the run
                    catch (Exception e) when (e is not OutOfMemoryException and not Microsoft.Data.Sqlite.SqliteException)
                    {
                        var verdict = await FailedAsync(file, false, e, attempt).ConfigureAwait(false);
                        if (verdict != Verdict.Retry)
                        {
                            return verdict == Verdict.Stop;
                        }
                    }
                }
                // the sentence only if it is missing or outdated (e.g. not after a vocabulary change that kept the type)
                if (!describe || !catalog.NeedsDescription(file.Id, Description!.Version))
                {
                    return false;
                }
            }
            else
            {
                imageType = catalog.ImageTypeOf(file.Id); // tags analysed already: only the sentence; status and tags stay
            }
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    frames ??= await Task.Run(() => Prepare(file, LocalPath(file)), ct).ConfigureAwait(false);
                    await DescribeAsync(file, frames, imageType).ConfigureAwait(false);
                    if (onlySentence)
                    {
                        batch.Add(file);
                    }
                    Succeeded();
                    return false;
                }
                catch (Exception e) when (e is not OutOfMemoryException and not Microsoft.Data.Sqlite.SqliteException)
                {
                    var verdict = await FailedAsync(file, true, e, attempt).ConfigureAwait(false);
                    if (verdict != Verdict.Retry)
                    {
                        return verdict == Verdict.Stop;
                    }
                }
            }
        }

        // The models are loaded before the first file, with a time limit of their own (a load may take minutes)
        if (todo.Count > 0)
        {
            try
            {
                var loads = await backend.PrepareAsync(ct).ConfigureAwait(false);
                if (loads.Count > 0)
                {
                    log.Info("Analysis", "Models loaded: " + string.Join(", ", loads.Select(l => string.Create(CultureInfo.InvariantCulture, $"{l.Model} {l.Took.TotalSeconds:0.0} s"))));
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                }
                else
                {
                    abort = e is TaskCanceledException ? StopReason.LoadTooSlow() : Cause(e);
                    log.Error("Analysis", $"Loading the models failed ({e.Message}) - no file was touched", e);
                }
            }
        }

        foreach (var file in todo)
        {
            if (abort is not null || cancelled)
            {
                break;
            }
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            progress?.Report(new(done, todo.Count, tagged, skipped, errors, file.RemotePath, lastFile, lastTags, clock.Elapsed)
            {
                LastStatus = lastStatus,
                LastDetail = lastDetail,
            });
            BeforeFile?.Invoke();
            if (await WorkOnAsync(file).ConfigureAwait(false))
            {
                break;
            }
            done++;
            // outside the file's try: whatever goes wrong with the upload is not this file's fault
            if (batch.Count >= BatchSize)
            {
                await FlushAsync().ConfigureAwait(false);
            }
        }

        // failures with no file after them: the test image decides; a pause or a stop leaves them uncounted
        if (pending.Count > 0 && !cancelled && abort is null)
        {
            var (ok, error) = await CrossCheckPendingAsync().ConfigureAwait(false);
            if (ok)
            {
                CountPending();
            }
            else if (!cancelled)
            {
                abort = Cause(error!);
                log.Error("Analysis", $"The test image failed too ({error!.Message}) - the cause is not the files", error);
            }
        }
        if (pending.Count > 0)
        {
            log.Warn("Analysis", $"{pending.Count} failed attempt(s) not counted ({(cancelled ? "the run was paused" : "the cause is not the files")}): "
                + string.Join(", ", pending.Take(5).Select(p => p.File.RemotePath)) + (pending.Count > 5 ? ", …" : ""));
            pending.Clear();
        }

        await FlushAsync().ConfigureAwait(false); // also after a pause or abort: what was analysed goes up
        var summary = new RunSummary(todo.Count, tagged, skipped, errors, cancelled, abort?.Ui, clock.Elapsed) { Described = described, Systemic = abort is not null };
        progress?.Report(new(done, todo.Count, tagged, skipped, errors, null, lastFile, lastTags, clock.Elapsed)
        {
            LastStatus = lastStatus,
            LastDetail = lastDetail,
        });
        var text = $"Run {(cancelled ? "cancelled" : abort is null ? "finished" : "stopped (error)")}: {tagged} analysed, " +
                   (describe ? $"{described} described, " : "") +
                   $"{skipped} skipped, {errors} errors, {clock.Elapsed:hh\\:mm\\:ss}" + (abort is null ? "" : " - " + abort.English);
        if (abort is null)
        {
            log.Info("Analysis", text);
        }
        else
        {
            log.Error("Analysis", text);
        }
        return summary;
    }

    internal string LocalPath(CatalogFile file) => LocalPath(account, file);

    /// <summary>
    /// The frames the models see (same decoding as the analysis, here at <paramref name="maxEdge"/>) - for the review
    /// view in the window. Read-only; throws <see cref="ImageException"/> if the file is not available locally.
    /// </summary>
    public static IReadOnlyList<byte[]> PreviewFrames(NextcloudAccount account, CatalogFile file, int maxEdge, FileSettings? files = null)
    {
        var local = LocalPath(account, file);
        EnsureWithinLimit(file, files ?? FileSettings.Default);
        if (file.Kind == MediaKind.Video)
        {
            return [.. VideoFrames.Extract(local, VideoFrameCount).Select(f => ImagePreparer.EncodeJpeg(f, maxEdge))];
        }
        return [ImagePreparer.PrepareJpeg(local, maxEdge)];
    }

    /// <summary>Throws (skip reason) if the file is larger than the limit of its kind.</summary>
    private static void EnsureWithinLimit(CatalogFile file, FileSettings files)
    {
        if (MediaFormats.Of(file.RemotePath) is { } format && files.IsTooLarge(format, file.Size))
        {
            var mb = files.Megabytes(format.SizeClass);
            throw format.SizeClass == SizeClass.Videos
                ? ImageException.Of(nameof(Strings.Image_VideoTooLarge), mb)
                : ImageException.Of(nameof(Strings.Image_FileTooLarge), mb);
        }
    }

    /// <summary>
    /// Local file for a catalog entry: only files on this PC (no links; a downloaded cloud placeholder is fine, an online-only
    /// one is never opened - that would make the Nextcloud client download it).
    /// </summary>
    public static string LocalPath(NextcloudAccount account, CatalogFile file)
    {
        var slash = file.RemotePath.LastIndexOf('/');
        var dir = slash <= 0 ? "/" : file.RemotePath[..slash];
        if (MediaScanner.ResolveRemoteDir(account, dir) is not { } resolved)
        {
            throw ImageException.Of(nameof(Strings.Image_FolderNotSynced));
        }
        var path = Path.Combine(resolved.LocalDir, file.RemotePath[(slash + 1)..]);
        if (!File.Exists(path))
        {
            throw ImageException.Of(nameof(Strings.Image_FileGone));
        }
        if (!MediaScanner.IsLocalFile(path))
        {
            throw ImageException.Of(nameof(Strings.Image_NotLocal));
        }
        return path;
    }

    private List<byte[]> Prepare(CatalogFile file, string local)
    {
        EnsureWithinLimit(file, Files);
        if (file.Kind == MediaKind.Video)
        {
            return [.. VideoFrames.Extract(local, VideoFrameCount).Select(f => ImagePreparer.EncodeJpeg(f))];
        }
        var jpeg = ImagePreparer.PrepareJpeg(local, out var w, out var h);
        if (Math.Max(w, h) < MinImageEdge)
        {
            throw ImageException.Of(nameof(Strings.Image_TooSmall), w, h);
        }
        return [jpeg];
    }
}

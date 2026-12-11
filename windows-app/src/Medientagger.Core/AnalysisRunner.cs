using System.Diagnostics;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

public sealed record AnalysisProgress(int Done, int Total, int Tagged, int Skipped, int Errors, string? Current, string? LastFile,
    IReadOnlyList<string>? LastTags, TimeSpan Elapsed);

public sealed record RunSummary(int Total, int Analyzed, int Skipped, int Errors, bool Cancelled, string? AbortReason, TimeSpan Elapsed)
{
    /// <summary>Files that got a new description in this run (with or without a new tag analysis).</summary>
    public int Described { get; init; }
}

/// <summary>
/// Analyses a list of catalog files: prepare frames (read-only, re-encoded without metadata) -> <see cref="TagPipeline"/>
/// -> store the result locally. Idempotent and resumable: files already analysed with the current pipeline are skipped.
/// A failing file never stops the run (it is marked and logged); only repeated model failures abort it, so a stopped
/// Ollama does not mark every file as failed. Nothing is uploaded here.
/// </summary>
public sealed class AnalysisRunner(NextcloudAccount account, TagPipeline pipeline, IVisionBackend backend, AppLog log, string databasePath)
{
    public const int MinImageEdge = 256;
    public const int VideoFrameCount = 3;
    public const int MaxConsecutiveModelErrors = 3;
    /// <summary>Unexpected exceptions (none of the known file/model errors) in a row that stop the run.</summary>
    public const int MaxConsecutiveUnexpectedErrors = 3;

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

        int done = 0, tagged = 0, skipped = 0, errors = 0, modelErrorsInRow = 0, unexpectedInRow = 0, described = 0;
        LocalText? abort = null;
        var cancelled = false;
        string? lastFile = null;
        IReadOnlyList<string>? lastTags = null;
        var batch = new List<CatalogFile>();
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
            catalog.MarkDescriptionFailed(file.Id, Description!.Version, file.Size, file.MtimeUnixMs) is var n && n >= Catalog.MaxAttempts
                ? $"given up after {n} attempts"
                : "tried again next run";

        // The sentence of one file whose tags are stored. A model error counts towards the stop like one of the tags;
        // Ollama not answering and a cancellation end the run as always. No sentence is stored on failure.
        async Task<LocalText?> DescribeAsync(CatalogFile file, IReadOnlyList<byte[]> frames, string? imageType)
        {
            var video = file.Kind == MediaKind.Video;
            var variant = Description!.VariantFor(imageType, video);
            try
            {
                var sw = Stopwatch.StartNew();
                var text = await Description.DescribeAsync(frames, variant, video, Describer!, ct).ConfigureAwait(false);
                catalog.SaveDescription(file.Id, text, variant, imageType, Description.Version, DateTimeOffset.UtcNow, file.Size, file.MtimeUnixMs,
                    variant == DescriptionVariant.None ? null : sw.ElapsedMilliseconds);
                described++;
                modelErrorsInRow = 0;
                return null;
            }
            catch (Exception e) when (e is VisionException || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                modelErrorsInRow++;
                log.Warn("Analysis", $"Description failed at {file.RemotePath} (tags kept, {Retry(file)}): {e.Message}");
                return modelErrorsInRow >= MaxConsecutiveModelErrors ? LocalText.Of(nameof(Strings.Run_AbortModelErrors), MaxConsecutiveModelErrors) : null;
            }
        }

        foreach (var file in todo)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            progress?.Report(new(done, todo.Count, tagged, skipped, errors, file.RemotePath, lastFile, lastTags, clock.Elapsed));
            if (describeOnlyIds.Contains(file.Id))
            {
                // tags analysed already: only the sentence; the file's status and tags stay whatever happens here
                try
                {
                    var frames = await Task.Run(() => Prepare(file, LocalPath(file)), ct).ConfigureAwait(false);
                    abort = await DescribeAsync(file, frames, catalog.ImageTypeOf(file.Id)).ConfigureAwait(false);
                    unexpectedInRow = 0;
                    batch.Add(file);
                }
                // cancelled (pause, or the app quits and stops its Ollama): a cut connection is part of it, not an error
                catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or HttpIOException or HttpRequestException)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception e) when (e is HttpIOException or HttpRequestException)
                {
                    abort = LocalText.Of(nameof(Strings.Run_AbortOllamaGone));
                    log.Error("Analysis", $"Ollama does not answer (at {file.RemotePath}, description)", e);
                    break;
                }
                catch (Exception e) when (e is ImageException or IOException or UnauthorizedAccessException)
                {
                    log.Warn("Analysis", $"Description skipped: {file.RemotePath} ({Retry(file)}) - {e.Message}");
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not Microsoft.Data.Sqlite.SqliteException)
                {
                    unexpectedInRow++;
                    log.Error("Analysis", $"Unexpected error at {file.RemotePath} (description, {Retry(file)})", e);
                    if (unexpectedInRow >= MaxConsecutiveUnexpectedErrors)
                    {
                        abort = LocalText.Of(nameof(Strings.Run_AbortUnexpectedErrors), MaxConsecutiveUnexpectedErrors);
                    }
                }
                done++;
                if (abort is not null)
                {
                    break;
                }
                if (batch.Count >= BatchSize)
                {
                    await FlushAsync().ConfigureAwait(false);
                }
                continue;
            }
            // a known error file failing again says nothing about Ollama or the program: it does not count towards the stops
            var retry = file.Status == FileStatus.Error;
            var sw = Stopwatch.StartNew();
            try
            {
                var local = LocalPath(file);
                var frames = await Task.Run(() => Prepare(file, local), ct).ConfigureAwait(false);
                var result = await pipeline.AnalyzeAsync(frames, backend, TextReader, file.Kind == MediaKind.Video, ct).ConfigureAwait(false);
                catalog.SaveAnalysis(file.Id, result, pipeline.Version, DateTimeOffset.UtcNow, sw.ElapsedMilliseconds, file.Size, file.MtimeUnixMs,
                    pipeline.VocabularyFingerprint);
                modelErrorsInRow = 0;
                unexpectedInRow = 0;
                tagged++;
                lastFile = file.RemotePath;
                lastTags = result.Tags;
                batch.Add(file);
                // the sentence only if it is missing or outdated (e.g. not after a vocabulary change that kept the type)
                if (describe && catalog.NeedsDescription(file.Id, Description!.Version))
                {
                    abort = await DescribeAsync(file, frames, result.ImageType).ConfigureAwait(false);
                    if (abort is not null)
                    {
                        done++;
                        break;
                    }
                }
            }
            catch (Exception e) when (ct.IsCancellationRequested && e is OperationCanceledException or HttpIOException or HttpRequestException)
            {
                cancelled = true;
                break;
            }
            catch (ImageException e)
            {
                skipped++;
                unexpectedInRow = 0;
                catalog.MarkFile(file.Id, FileStatus.Skipped, e.Message);
                log.Warn("Analysis", $"Skipped: {file.RemotePath} - {e.Message}");
            }
            // Ollama itself does not answer (stopped, crashed, ended by the program quitting): not the file's fault - no
            // failed attempt (after three the photo would be given up for good). The run ends at once.
            // Before the IOException branch: HttpIOException (connection cut while reading the answer) is an IOException.
            catch (Exception e) when (e is HttpRequestException or HttpIOException)
            {
                abort = LocalText.Of(nameof(Strings.Run_AbortOllamaGone));
                log.Error("Analysis", $"Ollama does not answer (at {file.RemotePath}, not counted against the file)", e);
                break;
            }
            catch (Exception e) when (e is VisionException or TaskCanceledException)
            {
                errors++;
                modelErrorsInRow += retry ? 0 : 1;
                catalog.MarkFailed(file.Id, "AI: " + e.Message, pipeline.Version);
                log.Error("Analysis", $"AI error at {file.RemotePath}", e);
                if (modelErrorsInRow >= MaxConsecutiveModelErrors)
                {
                    abort = LocalText.Of(nameof(Strings.Run_AbortModelErrors), MaxConsecutiveModelErrors);
                    break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors++;
                unexpectedInRow = 0;
                catalog.MarkFailed(file.Id, e.Message, pipeline.Version);
                log.Error("Analysis", $"File not readable: {file.RemotePath}", e);
            }
            // anything else a single file can trigger (decoder, Media Foundation, an odd model answer) marks only this
            // file; a database problem or running out of memory still stops the run
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not Microsoft.Data.Sqlite.SqliteException)
            {
                errors++;
                unexpectedInRow += retry ? 0 : 1;
                catalog.MarkFailed(file.Id, $"Unexpected: {e.GetType().Name}: {e.Message}", pipeline.Version);
                log.Error("Analysis", $"Unexpected error at {file.RemotePath}", e);
                if (unexpectedInRow >= MaxConsecutiveUnexpectedErrors)
                {
                    abort = LocalText.Of(nameof(Strings.Run_AbortUnexpectedErrors), MaxConsecutiveUnexpectedErrors);
                    break;
                }
            }
            done++;
            // outside the file's try: whatever goes wrong with the upload is not this file's fault
            if (batch.Count >= BatchSize)
            {
                await FlushAsync().ConfigureAwait(false);
            }
        }

        await FlushAsync().ConfigureAwait(false); // also after a pause or abort: what was analysed goes up
        var summary = new RunSummary(todo.Count, tagged, skipped, errors, cancelled, abort?.Ui, clock.Elapsed) { Described = described };
        progress?.Report(new(done, todo.Count, tagged, skipped, errors, null, lastFile, lastTags, clock.Elapsed));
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

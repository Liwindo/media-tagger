namespace Medientagger.Core;

/// <summary>
/// Uploads during the full run (continuously, about every 50 files). A failing upload (server
/// unreachable, token rejected, lock) never stops the analysis: it is logged and the files are retried with the next
/// batch; the next run starts with a catch-up over all analysed files anyway. Same rules as <see cref="TagUploader"/>.
/// </summary>
/// <param name="limit">The acceptable error rate in effect when the run started (it cannot be changed during a run).</param>
/// <param name="descriptionVersion">The version of the description step in effect; null = no descriptions are uploaded.</param>
/// <param name="imageTexts">The texts read in the images go to Nextcloud (false: none are sent or removed).</param>
public sealed class RunUploader(string databasePath, ITagServer server, AppLog log, ErrorLimit limit, SentenceVersion? descriptionVersion = null,
    bool imageTexts = true)
{
    private readonly HashSet<long> _pending = [];

    /// <summary>Files whose upload failed and is retried with the next batch.</summary>
    public int Pending => _pending.Count;

    public int Failures { get; private set; }

    public int AddedAi { get; private set; }

    public int AddedManual { get; private set; }

    public int Removed { get; private set; }

    /// <summary>Image texts stored or removed on the server.</summary>
    public int Texts { get; private set; }

    /// <summary>Descriptions stored or removed on the server.</summary>
    public int Descriptions { get; private set; }

    /// <summary>
    /// Analysed files the server does not know yet (the Nextcloud client still uploads them): their tags follow with the
    /// comparison at the start of a later run (counted, logged and named in the run's result).
    /// </summary>
    public int NotOnServer { get; private set; }

    private bool _toldNoTexts;
    private bool _toldNoDescriptions;

    /// <summary>
    /// The files whose tags the catch-up at the start of a full run may upload: analysed with the pipeline in effect and
    /// not queued after a vocabulary change. Others (e.g. analysed with a weaker strictness) are analysed again in the run
    /// and uploaded afterwards - their stored tags may be outdated. Applies a pending vocabulary change first.
    /// </summary>
    public static IReadOnlyList<long> CatchUpFiles(Catalog catalog, IReadOnlyList<CatalogFile> files, TagPipeline pipeline, DateTimeOffset now, AppLog? log = null)
    {
        VocabularyChanges.Apply(catalog, pipeline.Vocabulary, pipeline.Version, now, log);
        var outdated = catalog.NeedingAnalysis(files, pipeline.Version).Select(f => f.Id).ToHashSet();
        return [.. files.Where(f => f.Status == FileStatus.Done && !outdated.Contains(f.Id)).Select(f => f.Id)];
    }

    public async Task<UploadSummary?> UploadAsync(IEnumerable<long> fileIds, CancellationToken ct = default)
    {
        var ids = _pending.Concat(fileIds).ToHashSet();
        if (ids.Count == 0)
        {
            return null;
        }
        try
        {
            // plan and execute as one step: a tag the user removes on the "Dateien" page meanwhile is not uploaded again
            using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
            using var c = Catalog.Open(databasePath);
            var uploader = new TagUploader(c, server, limit, descriptionVersion, imageTexts);
            var plan = await uploader.PlanFilesAsync(ids, ct).ConfigureAwait(false);
            var s = plan.NothingToDo
                ? new UploadSummary(0, 0, 0, 0, 0, plan.NotOnServer.Count, 0)
                : await uploader.ExecuteAsync(plan, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            _pending.Clear();
            AddedAi += s.AddedAi;
            AddedManual += s.AddedManual;
            Removed += s.Removed;
            Texts += s.Texts;
            Descriptions += s.Descriptions;
            NotOnServer += s.NotOnServer;
            // also a batch of only files not on the server yet: otherwise the log would not show why nothing went up
            if (s.Files > 0 || s.GoneByUser > 0 || s.Errors > 0 || s.Texts > 0 || s.Descriptions > 0 || s.NotOnServer > 0)
            {
                log.Info("Upload", $"Run: {s.AddedAi} AI tags and {s.AddedManual} manual uploaded, {s.Removed} removed ({s.Files} files)" +
                                      (s.Texts > 0 ? $", {s.Texts} image texts stored or removed" : "") +
                                      (s.Descriptions > 0 ? $", {s.Descriptions} descriptions stored or removed" : "") +
                                      (s.GoneByUser > 0 ? $", {s.GoneByUser} deleted by the user" : "") +
                                      (s.Errors > 0 ? $", {s.Errors} rejected" : "") +
                                      (s.NotOnServer > 0 ? $", {s.NotOnServer} not on the server yet" : ""));
            }
            if (s.TextsUnsupported && !_toldNoTexts)
            {
                _toldNoTexts = true;
                log.Info("Upload", "Image texts not uploaded: the server app is older than 0.4.0 (tags are uploaded as usual)");
            }
            if (s.DescriptionsUnsupported && !_toldNoDescriptions)
            {
                _toldNoDescriptions = true;
                log.Info("Upload", "Descriptions not uploaded: the server app is older than 0.6.0 (tags and texts are uploaded as usual)");
            }
            return s;
        }
        // An unexpected server answer (JSON, missing field, duplicate id) must not stop the analysis either
        catch (Exception e) when (e is ServerApiException or HttpRequestException or TaskCanceledException or UploadLockedException
                                      or IOException or Microsoft.Data.Sqlite.SqliteException
                                      or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or InvalidOperationException)
        {
            foreach (var id in ids)
            {
                _pending.Add(id);
            }
            Failures++;
            log.Warn("Upload", $"Upload during the run failed ({ids.Count} files, caught up with the next batch): {e.Message}");
            return null;
        }
    }
}

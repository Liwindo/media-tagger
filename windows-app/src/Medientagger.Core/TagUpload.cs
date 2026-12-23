using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>A tag this program put on the server (<c>Gone</c>: the user deleted it there since).</summary>
public sealed record UploadRecord(long File, string Tag, TagSource Source, long FileId, bool Gone);

/// <summary>
/// The planned server change for one file. <see cref="Text"/>: the image text to send (see <see cref="ImageText"/>),
/// "" = remove ours from the server, null = leave the server's text alone. Recorded locally without a request:
/// <see cref="Adopt"/> = AI tags our analysis gives that already stand on the server with source ai but have no record
/// (adopted, so a cut-off upload leaves no tag without a record); <see cref="Stale"/> = records of an earlier server file of this path that
/// are not uploaded again - they are dropped.
/// </summary>
public sealed record UploadItem(
    CatalogFile File,
    long FileId,
    IReadOnlyList<string> AddAi,
    IReadOnlyList<string> RemoveAi,
    IReadOnlyList<string> AddManual,
    IReadOnlyList<string> GoneByUser,
    IReadOnlyList<string> Adopt,
    IReadOnlyList<string> Stale,
    string? Text = null)
{
    /// <summary>A change of the file's tags (texts are counted separately, see <see cref="UploadPlan.Texts"/>).</summary>
    public bool HasServerChange => AddAi.Count > 0 || RemoveAi.Count > 0 || AddManual.Count > 0;

    /// <summary>The description to send, "" = remove ours from the server, null = leave the server's alone.</summary>
    public string? Description { get; init; }

    /// <summary><see cref="Description"/> is the user's own sentence (or the removal of it): sent with source "manual".</summary>
    public bool DescriptionOwn { get; init; }
}

/// <summary>What an upload would do. Computed from the local review and the current server state.</summary>
public sealed record UploadPlan(IReadOnlyList<UploadItem> Items, IReadOnlyList<CatalogFile> NotOnServer, int Considered)
{
    public int AddAi => Items.Sum(i => i.AddAi.Count);
    public int RemoveAi => Items.Sum(i => i.RemoveAi.Count);
    public int AddManual => Items.Sum(i => i.AddManual.Count);
    public int GoneByUser => Items.Sum(i => i.GoneByUser.Count);
    /// <summary>Records written or dropped without a request (<see cref="UploadItem.Adopt"/>, <see cref="UploadItem.Stale"/>).</summary>
    public int LocalOnly => Items.Sum(i => i.Adopt.Count + i.Stale.Count);
    /// <summary>Files whose tags change.</summary>
    public int Files => Items.Count(i => i.HasServerChange);
    /// <summary>Image texts to store or remove.</summary>
    public int Texts => Items.Count(i => i.Text is not null);
    /// <summary>Descriptions to store or remove.</summary>
    public int Descriptions => Items.Count(i => i.Description is not null);
    public bool IsEmpty => Items.Count == 0;
    /// <summary>Nothing to send and nothing to record (a plan of only <see cref="GoneByUser"/> still records locally).</summary>
    public bool NothingToDo => Files == 0 && GoneByUser == 0 && Texts == 0 && Descriptions == 0 && LocalOnly == 0;
}

/// <summary>
/// <see cref="Texts"/>: image texts stored or removed on the server. <see cref="TextsUnsupported"/>: the server app is
/// older than 0.4.0 - texts were not sent (tags were).
/// </summary>
public sealed record UploadSummary(int Files, int AddedAi, int AddedManual, int Removed, int GoneByUser, int NotOnServer, int Errors,
    int Texts = 0, bool TextsUnsupported = false)
{
    /// <summary>Descriptions stored or removed on the server.</summary>
    public int Descriptions { get; init; }

    /// <summary>The server app is older than 0.6.0: descriptions were not sent (tags and texts were).</summary>
    public bool DescriptionsUnsupported { get; init; }
}

/// <summary>The measured error rate does not allow an upload (yet). <see cref="Text"/> says why in the UI language.</summary>
public sealed class UploadLockedException(LocalText text) : InvalidOperationException(text.English)
{
    public LocalText Text => text;
}

/// <summary>
/// Puts the reviewed tags of the trial files on the server. Rules:
/// <list type="bullet">
/// <item>Only when the current trial round passed the review (all files with tags reviewed, error rate &lt; 2 %).</item>
/// <item>AI tags only of files the user reviewed, never a tag the user marked wrong.</item>
/// <item>Tags the user entered as missing go up as manual tags; the program never removes manual tags.</item>
/// <item>The program removes only AI tags it uploaded itself according to the local database (table <c>uploads</c>).
/// Exception: an AI tag our analysis gives that stands on the server with source ai without a
/// record (e.g. the answer of an interrupted upload was lost) is recorded as ours - never a manual tag, never one our
/// analysis does not give.</item>
/// <item>A tag we uploaded that is gone from the server was deleted by the user: never uploaded again for that file -
/// also after the file got a new server id. Other records of an earlier server id do not count as
/// uploaded: the tags go up to the new one.</item>
/// <item>At most <see cref="ManualTags.ServerTagLimit"/> tags per file and request (the server rejects the whole request
/// otherwise); the rest goes with the next upload.</item>
/// <item>The text read in the image (server app 0.4.0+) goes up with the same release as the AI tags: from the review view only for
/// reviewed files, full run for every analysed file; only when it differs from what we sent last (table
/// <c>text_uploads</c>); a text that is no longer read is removed. Servers without the text endpoint get no texts,
/// the tags still go up.</item>
/// <item>The description (one sentence, server app 0.6.0+) has a release of its own (<see cref="DescriptionReviewStats"/>,
/// only with <paramref name="descriptionVersion"/>): from the review view only judged sentences, full run every current
/// one; a sentence the user marked wrong is never sent (ours is removed); an outdated one waits for the next description.
/// Servers without the endpoint get none; tags and texts still go up.</item>
/// </list>
/// Idempotent: a second run with nothing changed plans nothing.
/// </summary>
/// <param name="limit">The acceptable error rate (config.json → analysis.maxErrorPercent) that releases the uploads.</param>
/// <param name="descriptionVersion">The current version of the description step; null = no descriptions are uploaded.</param>
/// <param name="imageTexts">The texts read in the images go to Nextcloud (false: none are sent or removed).</param>
public sealed class TagUploader(Catalog catalog, ITagServer server, ErrorLimit limit, SentenceVersion? descriptionVersion = null, bool imageTexts = true)
{
    private static readonly StringComparer Tags = StringComparer.OrdinalIgnoreCase; // the server compares lower-cased tags

    /// <summary>Upload from the review view (its button): the trial files of all rounds; AI tags only of reviewed files.</summary>
    public Task<UploadPlan> PlanAsync(CancellationToken ct = default) => PlanCoreAsync(null, ct);

    /// <summary>
    /// Full run: these files, every analysed one - their AI tags go up without an individual review (the measured
    /// error rate of the trial rounds released the run). Tags the user rejected are still never uploaded.
    /// </summary>
    public Task<UploadPlan> PlanFilesAsync(IEnumerable<long> fileIds, CancellationToken ct = default) => PlanCoreAsync([.. fileIds], ct);

    /// <summary>
    /// The upload is released when the current trial round passed the review (or the user started anyway, see
    /// <see cref="ReleaseState"/>). Internal: a run starts through <see cref="ReleaseForRun"/>, which also
    /// records the release - the app cannot skip that by calling this check alone.
    /// </summary>
    internal static void EnsureReleased(Catalog catalog, ErrorLimit limit)
    {
        if (ReviewLock(catalog, limit) is { } locked)
        {
            throw new UploadLockedException(locked);
        }
    }

    /// <summary>Why the review does not release the upload (null = it does): incomplete, or above the limit.</summary>
    private static LocalText? ReviewLock(Catalog catalog, ErrorLimit limit)
    {
        var state = ReleaseState.Of(catalog, limit);
        var gate = state.Stats;
        return state.Released ? null
            : gate.Complete ? LocalText.Of(nameof(Texts.Strings.Upload_LockedRate), gate.ErrorRate, limit.Text())
            : LocalText.Of(nameof(Texts.Strings.Upload_LockedIncomplete));
    }

    /// <summary>
    /// Start of a full or background run: the upload must be released (<see cref="EnsureReleased"/>), and that release is
    /// recorded for the current trial round under <paramref name="pipeline"/> - a sample file analysed again later
    /// with the same pipeline (e.g. after newly approved names) then no longer revokes it. The round must have been
    /// analysed with <paramref name="pipeline"/> - a review of another pipeline (other strictness or tag language) never
    /// releases this one; the trial run analyses the sample again first. With other models not even that - only a
    /// fresh sample, reviewed with these models (<see cref="RunLock"/>).
    /// </summary>
    public static void ReleaseForRun(Catalog catalog, ErrorLimit limit, string pipeline, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (RunLock(catalog, limit, pipeline) is { } locked) // the check comes first: a locked round is never recorded
        {
            throw new UploadLockedException(locked);
        }
        catalog.RecordRelease(catalog.MainTrialRound(), pipeline, now);
    }

    /// <summary>Whether <see cref="ReleaseForRun"/> would start a run with <paramref name="pipeline"/> (records nothing).</summary>
    public static bool ReleasedForRun(Catalog catalog, ErrorLimit limit, string pipeline) => RunLock(catalog, limit, pipeline) is null;

    /// <summary>
    /// Why a full or background run with <paramref name="pipeline"/> may not start (null = it may), in this order:
    /// the sample was reviewed with other models - a fresh sample is needed; the review is
    /// incomplete or above the limit; the sample was analysed with another pipeline - the trial run first.
    /// </summary>
    public static LocalText? RunLock(Catalog catalog, ErrorLimit limit, string pipeline)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(pipeline);
        if (NeedsFreshSample(catalog, pipeline))
        {
            return LocalText.Of(nameof(Texts.Strings.Upload_LockedModels));
        }
        return ReviewLock(catalog, limit)
            ?? (NeedsTrialRun(catalog, pipeline) ? LocalText.Of(nameof(Texts.Strings.Upload_LockedOutdated)) : null);
    }

    /// <summary>
    /// Files of the current sample were analysed with another pipeline than <paramref name="pipeline"/> (other
    /// strictness or tag language) - the full run waits until the trial run has analysed them again with it.
    /// </summary>
    public static bool NeedsTrialRun(Catalog catalog, string pipeline)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.TrialAnalysesOfOtherPipeline(catalog.MainTrialRound(), pipeline) > 0;
    }

    /// <summary>
    /// The current sample was reviewed with other models than those of
    /// <paramref name="pipeline"/> - neither the trial run nor its review can release them; a new sample is needed.
    /// </summary>
    public static bool NeedsFreshSample(Catalog catalog, string pipeline)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.TrialReviewsOfOtherModels(catalog.MainTrialRound(), ModelIdentity.PartOf(pipeline)) > 0;
    }

    private async Task<UploadPlan> PlanCoreAsync(HashSet<long>? fullRun, CancellationToken ct)
    {
        EnsureReleased(catalog, limit);
        // review view: files whose tags the user looked at, entered missing tags for, or whose sentence the user judged
        var trialFiles = fullRun is null ? catalog.AllTrialFiles() : [];
        var judgedFiles = fullRun is null && descriptionVersion is not null
            ? catalog.DescriptionReviews(trialFiles.Select(f => f.Id)).Keys.ToHashSet()
            : [];
        var items = fullRun is null
            ? catalog.ReviewItems(trialFiles).Where(i => i.Reviewed || i.Missing.Count > 0 || judgedFiles.Contains(i.File.Id)).ToList()
            : [.. catalog.ReviewItems(catalog.FilesById(fullRun))];
        // RAW files: their AI tags only after a RAW review round passed - the main release does not
        // cover them; tags the user entered as missing are the user's own and go up anyway
        var rawReleased = RawReleaseState.Of(catalog, limit).Released;
        bool AiAllowed(ReviewItem i) => (fullRun is not null || i.Reviewed)
            && (rawReleased || MediaFormats.Of(i.File.RemotePath)?.Group != FormatGroup.Raw);
        if (items.Count == 0)
        {
            return new UploadPlan([], [], 0);
        }
        var records = catalog.Uploads(items.Select(i => i.File.Id)).ToLookup(u => u.File);
        var resolved = await server.ResolveAsync(items.Select(i => i.File.RemotePath), ct).ConfigureAwait(false);
        var onServer = new List<(ReviewItem Item, long FileId)>();
        var notOnServer = new List<CatalogFile>();
        var taken = new HashSet<long>();
        foreach (var i in items)
        {
            // Two local paths on one server file (rare) - one plan per server file, the other path waits
            if (resolved.TryGetValue(i.File.RemotePath, out var rf) && rf is not null && taken.Add(rf.Id))
            {
                onServer.Add((i, rf.Id));
            }
            else
            {
                notOnServer.Add(i.File); // not synced (yet) - next run
            }
        }
        var serverTags = onServer.Count == 0 ? new Dictionary<long, IReadOnlyList<TagEntry>>()
            : await server.QueryAsync(onServer.Select(x => x.FileId).Distinct(), ct).ConfigureAwait(false);
        var sentTexts = server.TextsSupported && imageTexts ? catalog.TextUploads(onServer.Select(x => x.Item.File.Id)) : null;
        var describing = descriptionVersion is not null && server.DescriptionsSupported;
        var describeReleased = describing && DescriptionReviewStats.Of(catalog, limit, descriptionVersion!).Passed;
        var localIds = onServer.Select(x => x.Item.File.Id).ToList();
        var sentences = describing ? catalog.CurrentDescriptions(localIds, descriptionVersion!) : null;
        var sentDescriptions = describing ? catalog.DescriptionUploads(localIds) : null;
        var judgedSentences = describing ? catalog.DescriptionReviews(localIds) : null;
        // the user's own sentences, and those of them on the server; they need a server app that knows whose a sentence is
        var ownSentences = describing ? catalog.OwnDescriptions(localIds) : new Dictionary<long, string>();
        var ownSent = describing ? catalog.OwnDescriptionUploads(localIds) : new HashSet<long>();
        var ownAllowed = (ownSentences.Count > 0 || ownSent.Count > 0) && await server.DescriptionSourcesSupportedAsync(ct).ConfigureAwait(false);

        var planned = new List<UploadItem>();
        foreach (var (item, fileId) in onServer)
        {
            var present = serverTags.TryGetValue(fileId, out var st) ? st : [];
            var presentAny = present.Select(t => t.Tag).ToHashSet(Tags);
            var presentManual = present.Where(t => t.Source == "manual").Select(t => t.Tag).ToHashSet(Tags);
            var presentAi = present.Where(t => t.Source == "ai").Select(t => t.Tag).ToHashSet(Tags);
            var mine = records[item.File.Id].ToList();
            // Records of an earlier server file of this path (new id after delete + upload, move out and back ...)
            var current = mine.Where(u => u.FileId == fileId).ToList();
            var stale = mine.Where(u => u.FileId != fileId && !u.Gone).ToList();

            var gone = current.Where(u => !u.Gone && !presentAny.Contains(u.Tag)).Select(u => u.Tag).ToList();
            var blocked = mine.Where(u => u.Gone).Select(u => u.Tag).Concat(gone).ToHashSet(Tags); // a deletion stays one

            var manual = item.Missing.Where(t => !blocked.Contains(t)).ToHashSet(Tags);
            // review view: AI tags only for reviewed files (an unreviewed, re-analysed file keeps what is on the server untouched);
            // full run: every analysed file
            var ai = AiAllowed(item)
                ? item.Result.Tags.Where(t => !item.Wrong.Contains(t) && !blocked.Contains(t) && !manual.Contains(t)).ToHashSet(Tags)
                : [];
            var recorded = current.Where(u => !u.Gone).Select(u => u.Tag).ToHashSet(Tags);
            // The server takes at most ServerTagLimit tags per file and request - removals first, the rest next time
            var removeAi = AiAllowed(item)
                ? current.Where(u => u.Source == TagSource.Ai && !u.Gone && presentAny.Contains(u.Tag) && !ai.Contains(u.Tag) && !manual.Contains(u.Tag))
                      .Select(u => u.Tag).Take(ManualTags.ServerTagLimit).ToList()
                : [];
            var addAi = ai.Where(t => !presentAny.Contains(t)).Order(StringComparer.Ordinal).Take(ManualTags.ServerTagLimit - removeAi.Count).ToList();
            var adopt = ai.Where(t => presentAi.Contains(t) && !recorded.Contains(t)).Order(StringComparer.Ordinal).ToList();
            var addManual = manual.Where(t => !presentManual.Contains(t)).Order(StringComparer.Ordinal).Take(ManualTags.ServerTagLimit).ToList();
            var again = addAi.Concat(adopt).Concat(addManual).ToHashSet(Tags);
            var dropped = stale.Where(u => !again.Contains(u.Tag)).Select(u => u.Tag).ToList();
            var text = sentTexts is not null && AiAllowed(item) ? TextChangeOf(item, fileId, sentTexts) : null;
            var (description, own) = sentences is not null ? OwnChangeOf(item, fileId, sentDescriptions!) ?? (DescriptionChangeOf(item, fileId, sentences, sentDescriptions!, judgedSentences!), false)
                : ((string?)null, false);
            if (addAi.Count > 0 || removeAi.Count > 0 || addManual.Count > 0 || gone.Count > 0 || adopt.Count > 0 || dropped.Count > 0
                || text is not null || description is not null)
            {
                planned.Add(new UploadItem(item.File, fileId, addAi, removeAi, addManual, gone, adopt, dropped, text) { Description = description, DescriptionOwn = own });
            }
        }
        return new UploadPlan(planned, notOnServer, items.Count);

        // The user's own sentence comes first: sent as the user's own (no release, also RAW), unless the server holds it
        // so already. Taken back ("use the sentence of the models"): ours comes off - the server lets no sentence of the
        // models replace it, that one follows with the next comparison. Null: no own sentence involved (the rule of the
        // models' sentences applies); (null, true): the own sentence waits for a server app that knows whose a sentence is.
        (string? Text, bool Own)? OwnChangeOf(ReviewItem item, long fileId, IReadOnlyDictionary<long, (long FileId, string Hash)> sent)
        {
            var mine = ownSentences.TryGetValue(item.File.Id, out var t) ? t : null;
            var onServer = ownSent.Contains(item.File.Id);
            if (mine is null && !onServer)
            {
                return null;
            }
            if (!ownAllowed)
            {
                return (null, true);
            }
            if (mine is null)
            {
                return ("", true);
            }
            return onServer && sent.TryGetValue(item.File.Id, out var h) && h.FileId == fileId && h.Hash == ImageText.Hash(mine) ? (null, true) : (mine, true);
        }

        // The sentence to send, "" to remove ours, null to leave the server alone (no current sentence, not released, not
        // judged in the review view, RAW without its release, or already there). A sentence the user marked wrong - the
        // current one or the one on the server - is removed, also without a release.
        string? DescriptionChangeOf(ReviewItem item, long fileId, IReadOnlyDictionary<long, string> current,
            IReadOnlyDictionary<long, (long FileId, string Hash)> sent, IReadOnlyDictionary<long, (string Text, bool Wrong)> judged)
        {
            var had = sent.TryGetValue(item.File.Id, out var h) ? h : ((long FileId, string Hash)?)null;
            var text = current.TryGetValue(item.File.Id, out var t) ? t : null;
            var judgement = judged.TryGetValue(item.File.Id, out var j) ? j : ((string Text, bool Wrong)?)null;
            if (judgement is { Wrong: true } wrong && (wrong.Text == text || had?.Hash == ImageText.Hash(wrong.Text)))
            {
                return had is null ? null : "";
            }
            if (!describeReleased || text is null || (!rawReleased && MediaFormats.Of(item.File.RemotePath)?.Group == FormatGroup.Raw))
            {
                return null;
            }
            if (fullRun is null && judgement?.Text != text)
            {
                return null; // review view: only sentences the user judged
            }
            if (text.Length == 0)
            {
                return had is null ? null : "";
            }
            return had is { } s && s.FileId == fileId && s.Hash == ImageText.Hash(text) ? null : text;
        }
    }

    /// <summary>
    /// The text to send for this file, "" to remove ours, null when the server already has the right one. A record of an
    /// earlier server file means nothing is on the current one: a text is sent; "" clears the record (the server
    /// answers "unchanged").
    /// </summary>
    private static string? TextChangeOf(ReviewItem item, long fileId, IReadOnlyDictionary<long, (long FileId, string Hash)> sent)
    {
        var text = ImageText.ForServer(item.Result.Text);
        var had = sent.TryGetValue(item.File.Id, out var h) ? h : ((long FileId, string Hash)?)null;
        if (text.Length == 0)
        {
            return had is null ? null : "";
        }
        return had is { } s && s.FileId == fileId && s.Hash == ImageText.Hash(text) ? null : text;
    }

    public async Task<UploadSummary> ExecuteAsync(UploadPlan plan, DateTimeOffset now, CancellationToken ct = default)
    {
        foreach (var i in plan.Items)
        {
            foreach (var t in i.GoneByUser)
            {
                catalog.MarkUploadGone(i.File.Id, t, now);
            }
            foreach (var t in i.Adopt)
            {
                catalog.RecordUpload(i.File.Id, t, TagSource.Ai, i.FileId, now); // ours, already on the server
            }
            foreach (var t in i.Stale)
            {
                catalog.ForgetUpload(i.File.Id, t); // a record of an earlier server file, not uploaded again
            }
        }
        var byId = plan.Items.ToDictionary(i => i.FileId); // one item per server file (PlanCoreAsync)
        int addedAi = 0, addedManual = 0, removed = 0;
        var errors = new HashSet<long>();

        var aiChanges = plan.Items.Where(i => i.AddAi.Count > 0 || i.RemoveAi.Count > 0).Select(i => new TagChange(i.FileId, i.AddAi, i.RemoveAi)).ToList();
        if (aiChanges.Count > 0)
        {
            await ApplyAndRecordAsync(aiChanges, TagSource.Ai, r =>
            {
                var item = Matched(r);
                if (item is null)
                {
                    return;
                }
                foreach (var t in Strings(r, "added"))
                {
                    catalog.RecordUpload(item.File.Id, Planned(item.AddAi, t), TagSource.Ai, item.FileId, now);
                    addedAi++;
                }
                foreach (var t in Strings(r, "removed"))
                {
                    catalog.ForgetUpload(item.File.Id, Planned(item.RemoveAi, t));
                    removed++;
                }
                // A removal the server leaves alone - the tag is the user's now (taken over as manual tag in
                // Nextcloud): never again ours as AI tag, so it is not planned for removal on every upload
                foreach (var t in Strings(r, "unchanged").Where(t => item.RemoveAi.Contains(t, Tags)))
                {
                    catalog.MarkUploadGone(item.File.Id, Planned(item.RemoveAi, t), now);
                }
            }, ct).ConfigureAwait(false);
        }

        var manualChanges = plan.Items.Where(i => i.AddManual.Count > 0).Select(i => new TagChange(i.FileId, i.AddManual, [])).ToList();
        if (manualChanges.Count > 0)
        {
            await ApplyAndRecordAsync(manualChanges, TagSource.Manual, r =>
            {
                var item = Matched(r);
                if (item is null)
                {
                    return;
                }
                foreach (var t in Strings(r, "added"))
                {
                    catalog.RecordUpload(item.File.Id, Planned(item.AddManual, t), TagSource.Manual, item.FileId, now);
                    addedManual++;
                }
            }, ct).ConfigureAwait(false);
        }

        UploadItem? Matched(System.Text.Json.JsonElement r)
        {
            var (item, ok) = Match(r, byId);
            if (item is null || !ok)
            {
                errors.Add(r.GetProperty("fileId").GetInt64());
                return null;
            }
            return item;
        }

        // texts last: a server without the text endpoint must not cost the tags anything
        var (texts, textsUnsupported) = await ApplyTextsAsync(plan, byId, errors, now, ct).ConfigureAwait(false);
        var (descriptions, descriptionsUnsupported) = await ApplyDescriptionsAsync(plan, byId, errors, now, ct).ConfigureAwait(false);
        return new UploadSummary(plan.Files, addedAi, addedManual, removed, plan.GoneByUser, plan.NotOnServer.Count, errors.Count,
            texts, textsUnsupported)
        {
            Descriptions = descriptions,
            DescriptionsUnsupported = descriptionsUnsupported,
        };
    }

    private async Task<(int Changed, bool Unsupported)> ApplyDescriptionsAsync(UploadPlan plan, Dictionary<long, UploadItem> byId, HashSet<long> errors,
        DateTimeOffset now, CancellationToken ct)
    {
        var changes = plan.Items.Where(i => i.Description is not null)
            .Select(i => new TextChange(i.FileId, i.Description!, i.DescriptionOwn ? TextChange.Manual : null)).ToList();
        if (changes.Count == 0)
        {
            return (0, false);
        }
        IReadOnlyDictionary<long, string> results;
        Exception? failed = null;
        try
        {
            results = await server.ApplyDescriptionsAsync(changes, ct).ConfigureAwait(false);
        }
        catch (DescriptionsNotSupportedException)
        {
            return (0, true);
        }
        catch (PartialApplyException e)
        {
            // a later block failed: the answers of the blocks the server did are recorded, then the error goes on
            (results, failed) = (Answers(e.Results), e.InnerException ?? e);
        }
        // a sentence of the models went up: only a passed review plans one (removals and the user's own need none)
        if (changes.Any(c => c.Text.Length > 0 && c.Source is null && results.ContainsKey(c.FileId)))
        {
            catalog.RecordDescriptionRelease(catalog.MainTrialRound(), descriptionVersion!.Base, now);
        }
        var changed = 0;
        foreach (var (fileId, result) in results)
        {
            if (!byId.TryGetValue(fileId, out var item) || item.Description is null)
            {
                errors.Add(fileId);
                continue;
            }
            switch (result)
            {
                case "stored" or "unchanged" when item.Description.Length > 0:
                    catalog.RecordDescriptionUpload(item.File.Id, item.FileId, ImageText.Hash(item.Description), now, item.DescriptionOwn);
                    changed += result == "stored" ? 1 : 0;
                    break;
                case "removed" or "unchanged" when item.Description.Length == 0:
                    catalog.ForgetDescriptionUpload(item.File.Id);
                    changed += result == "removed" ? 1 : 0;
                    break;
                default:
                    errors.Add(fileId);
                    break;
            }
        }
        if (failed is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
        }
        return (changed, false);
    }

    // the answers of texts/apply and descriptions/apply: file id → result
    private static Dictionary<long, string> Answers(IEnumerable<System.Text.Json.JsonElement> answers) =>
        answers.ToDictionary(a => a.GetProperty("fileId").GetInt64(), a => a.GetProperty("result").GetString() ?? "");

    private async Task<(int Changed, bool Unsupported)> ApplyTextsAsync(UploadPlan plan, Dictionary<long, UploadItem> byId, HashSet<long> errors,
        DateTimeOffset now, CancellationToken ct)
    {
        var changes = plan.Items.Where(i => i.Text is not null).Select(i => new TextChange(i.FileId, i.Text!)).ToList();
        if (changes.Count == 0)
        {
            return (0, false);
        }
        IReadOnlyDictionary<long, string> results;
        Exception? failed = null;
        try
        {
            results = await server.ApplyTextsAsync(changes, ct).ConfigureAwait(false);
        }
        catch (TextsNotSupportedException)
        {
            return (0, true);
        }
        catch (PartialApplyException e)
        {
            // a later block failed: the answers of the blocks the server did are recorded, then the error goes on
            (results, failed) = (Answers(e.Results), e.InnerException ?? e);
        }
        var changed = 0;
        foreach (var (fileId, result) in results)
        {
            if (!byId.TryGetValue(fileId, out var item) || item.Text is null)
            {
                errors.Add(fileId); // an answer for a file we did not send
                continue;
            }
            switch (result)
            {
                case "stored" or "unchanged" when item.Text.Length > 0:
                    catalog.RecordTextUpload(item.File.Id, item.FileId, ImageText.Hash(item.Text), now);
                    changed += result == "stored" ? 1 : 0;
                    break;
                case "removed" or "unchanged" when item.Text.Length == 0:
                    catalog.ForgetTextUpload(item.File.Id);
                    changed += result == "removed" ? 1 : 0;
                    break;
                default:
                    errors.Add(fileId); // not_accessible (deleted, unshared) or unknown: tried again next time
                    break;
            }
        }
        if (failed is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
        }
        return (changed, false);
    }

    /// <summary>
    /// Sends the changes and hands every answer to <paramref name="record"/>. When a later block fails, the answers
    /// of the blocks the server did are recorded first, then the original error goes on.
    /// </summary>
    private async Task ApplyAndRecordAsync(IReadOnlyList<TagChange> changes, TagSource source, Action<System.Text.Json.JsonElement> record, CancellationToken ct)
    {
        IReadOnlyList<System.Text.Json.JsonElement> results;
        try
        {
            results = await server.ApplyAsync(changes, source, ct).ConfigureAwait(false);
        }
        catch (PartialApplyException e)
        {
            foreach (var r in e.Results)
            {
                record(r);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException ?? e).Throw();
            throw; // not reached
        }
        foreach (var r in results)
        {
            record(r);
        }
    }

    private static (UploadItem? Item, bool Ok) Match(System.Text.Json.JsonElement r, Dictionary<long, UploadItem> byId)
    {
        var id = r.GetProperty("fileId").GetInt64();
        return (byId.GetValueOrDefault(id), !r.TryGetProperty("error", out _));
    }

    private static IEnumerable<string> Strings(System.Text.Json.JsonElement r, string name) =>
        r.TryGetProperty(name, out var a) ? a.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0) : [];

    /// <summary>Our own spelling of a tag the server echoed back (it may normalise; we store what we planned).</summary>
    private static string Planned(IReadOnlyList<string> planned, string echoed) => planned.FirstOrDefault(p => Tags.Equals(p, echoed)) ?? echoed;
}

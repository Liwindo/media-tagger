using System.Text.Json;

namespace Medientagger.Core;

/// <summary>
/// One change to the tags on the server at a time in this program. The upload of a run batch (plan +
/// execute), the removal of all AI tags (per block) and every change on the "Dateien" page take it, so a tag the user
/// removes in the window cannot be uploaded again by a batch that was planned a moment earlier. Never nested.
/// </summary>
public static class TagServerLock
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<IDisposable> EnterAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser();
    }

    private sealed class Releaser : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Gate.Release();
            }
        }
    }
}

/// <summary>Where a tag shown on the "Dateien" page comes from.</summary>
public enum FileTagOrigin
{
    /// <summary>Set by the analysis of this program (on the server or waiting for the full run).</summary>
    Ai,

    /// <summary>Added by the user in this program ("Dateien" page or "Fehlt ein Tag?" in the review view).</summary>
    Manual,

    /// <summary>On the server but not set by this program according to its database: set in Nextcloud, on another PC, or taken over there.</summary>
    Elsewhere,
}

public enum FileTagState
{
    OnServer,

    /// <summary>A manual tag that is not on the server yet (server not reachable, file not synced) - uploaded automatically later.</summary>
    Pending,

    /// <summary>An AI tag that goes to the server with the full run.</summary>
    WaitsForRun,
}

/// <summary>A tag of a file as the "Dateien" page shows it. <see cref="Removable"/>: only tags this program set.</summary>
public sealed record FileTag(string Tag, FileTagOrigin Origin, FileTagState State, bool Removable);

/// <summary>What the page knows about the server for this file.</summary>
public enum ServerView
{
    /// <summary>The server's tags of the file are known.</summary>
    Known,

    /// <summary>No token stored: tags as far as the local database knows them.</summary>
    NoToken,

    /// <summary>The file is not on the server (yet): not synced.</summary>
    NotSynced,

    /// <summary>The server did not answer (or failed): local knowledge only.</summary>
    Unreachable,

    /// <summary>The server rejected the token (never sent again in this process).</summary>
    TokenRejected,
}

public sealed record FileTagView(IReadOnlyList<FileTag> Tags, ServerView Server, string? Error = null);

public enum AddOutcome
{
    /// <summary>On the server now.</summary>
    Uploaded,

    /// <summary>Saved locally; goes up automatically once the server is reachable and the file synced.</summary>
    Pending,

    /// <summary>The file has this tag already (manual, or an AI tag that is not rejected).</summary>
    AlreadyThere,
}

public enum RemoveOutcome
{
    /// <summary>Gone from the server (or never there) and from the local database.</summary>
    Removed,

    /// <summary>An AI tag that was not uploaded yet: it never will be for this file.</summary>
    NotUploaded,

    /// <summary>The tag is no longer an AI tag on the server (the user took it over in Nextcloud): left there, never uploaded again as AI tag.</summary>
    TakenOver,

    /// <summary>Not set by this program - only removable in Nextcloud.</summary>
    NotOurs,

    /// <summary>The server is needed and was not reachable (or rejected the token): nothing changed.</summary>
    Failed,
}

/// <summary>
/// One automatic sync: manual tags uploaded and still waiting; AI tags and sentences marked wrong in a checked file taken
/// off the server and still waiting.
/// </summary>
public sealed record ManualSyncSummary(int Uploaded, int StillPending, int Removed = 0, int RemovalsPending = 0,
    int DescriptionsRemoved = 0, int DescriptionRemovalsPending = 0)
{
    /// <summary>Own sentences taken off the server because the descriptions were switched off with "remove".</summary>
    public int DescriptionsCleared { get; init; }

    /// <summary>Own image texts taken off the server because the image texts were switched off with "remove".</summary>
    public int TextsCleared { get; init; }

    /// <summary>Own sentences and texts such a switch still has to take off (tried again later).</summary>
    public int ClearsPending { get; init; }

    /// <summary>The user's own sentences stored on the server, and taken back ones removed there.</summary>
    public int OwnDescriptions { get; init; }

    /// <summary>The user's own sentences and their removals still waiting (file not synced, older server app, …).</summary>
    public int OwnDescriptionsPending { get; init; }

    /// <summary>They wait because the server app does not tell the user's own sentences from the models' (older than 1.0.0).</summary>
    public bool OwnDescriptionsNeedServerApp { get; init; }
}

/// <summary>
/// Manual tags in the window: every file of the folder selection can get the user's own tags
/// (free words with the server's tag rules, vocabulary spelling taken over by the caller); they go to the server at once
/// as manual tags, or - server not reachable, file not synced - later automatically (<see cref="SyncPendingAsync"/>).
/// One set per file together with "Fehlt ein Tag?" of the review view (table <c>review_missing</c>).
/// Removing follows the user's rule "the program removes only tags it set itself according to its own database":
/// manual tags it uploaded (table <c>uploads</c>), AI tags it uploaded (with source "ai": the server leaves a tag the user
/// took over alone) and AI tags not uploaded yet (marked rejected, never uploaded). Tags set in Nextcloud or elsewhere are
/// shown but never removed. A removed AI tag is never set again for that file.
/// </summary>
public sealed class ManualTags(Catalog catalog, ITagServer? server)
{
    private static readonly StringComparer Tags = StringComparer.OrdinalIgnoreCase; // the server compares lower-cased tags

    /// <summary>
    /// The tags of a file from the local facts and, if known, the server's tags (<paramref name="onServer"/> null =
    /// unknown: the local upload records stand for the server). Pure; order: AI tags, manual tags, others.
    /// <paramref name="serverFileId"/>: the file's current server id, when known - records of an earlier server file are
    /// not on it (not uploaded yet, no deletion by the user); a deletion stays one.
    /// </summary>
    public static IReadOnlyList<FileTag> Combine(IReadOnlyList<string> aiTags, IReadOnlySet<string> wrong, IReadOnlyCollection<string> manual,
        IReadOnlyList<UploadRecord> records, IReadOnlyList<TagEntry>? onServer, long? serverFileId = null)
    {
        if (serverFileId is { } sid)
        {
            records = [.. records.Where(r => r.Gone || r.FileId == sid)];
        }
        var mine = records.Where(r => !r.Gone).GroupBy(r => r.Tag, Tags).ToDictionary(g => g.Key, g => g.First(), Tags);
        var deleted = records.Where(r => r.Gone).Select(r => r.Tag).ToHashSet(Tags);
        var list = new List<FileTag>();
        var shown = new HashSet<string>(Tags);
        if (onServer is null)
        {
            foreach (var r in mine.Values)
            {
                list.Add(new FileTag(r.Tag, r.Source == TagSource.Manual ? FileTagOrigin.Manual : FileTagOrigin.Ai, FileTagState.OnServer, true));
                shown.Add(r.Tag);
            }
        }
        else
        {
            foreach (var e in onServer)
            {
                if (!shown.Add(e.Tag))
                {
                    continue;
                }
                var rec = mine.GetValueOrDefault(e.Tag);
                // ours only while the server still has it with the source we set: a manual tag over our AI tag is the user's
                var ours = rec is not null && (rec.Source == TagSource.Manual ? e.Source == "manual" : e.Source == "ai");
                list.Add(ours
                    ? new FileTag(e.Tag, rec!.Source == TagSource.Manual ? FileTagOrigin.Manual : FileTagOrigin.Ai, FileTagState.OnServer, true)
                    : new FileTag(e.Tag, FileTagOrigin.Elsewhere, FileTagState.OnServer, false));
            }
            // recorded but no longer on the server: the user deleted it there (never shown or set again)
            foreach (var r in mine.Values.Where(r => !shown.Contains(r.Tag)))
            {
                deleted.Add(r.Tag);
            }
        }
        foreach (var t in manual.Where(t => !shown.Contains(t) && !deleted.Contains(t) && !mine.ContainsKey(t)))
        {
            list.Add(new FileTag(t, FileTagOrigin.Manual, FileTagState.Pending, true));
            shown.Add(t);
        }
        foreach (var t in aiTags.Where(t => !wrong.Contains(t) && !shown.Contains(t) && !deleted.Contains(t) && !mine.ContainsKey(t) && !manual.Contains(t, Tags)))
        {
            list.Add(new FileTag(t, FileTagOrigin.Ai, FileTagState.WaitsForRun, true));
            shown.Add(t);
        }
        return [.. list.OrderBy(t => t.Origin).ThenBy(t => t.Tag, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The tags of one file as far as the local database knows them (no request, no waiting) - shown first.</summary>
    public IReadOnlyList<FileTag> LocalTags(CatalogFile file)
    {
        var local = Local(file);
        return Combine(local.Ai, local.Wrong, local.Manual, local.Records, null);
    }

    /// <summary>The tags of one file: local facts plus the server's tags when a server is given and answers.</summary>
    public async Task<FileTagView> LoadAsync(CatalogFile file, CancellationToken ct = default)
    {
        using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
        var local = Local(file);
        if (server is null)
        {
            return new FileTagView(Combine(local.Ai, local.Wrong, local.Manual, local.Records, null), ServerView.NoToken);
        }
        try
        {
            var id = await ResolveAsync(file, ct).ConfigureAwait(false);
            if (id is null)
            {
                return new FileTagView(Combine(local.Ai, local.Wrong, local.Manual, local.Records, null), ServerView.NotSynced);
            }
            var tags = (await server.QueryAsync([id.Value], ct).ConfigureAwait(false)).GetValueOrDefault(id.Value) ?? [];
            return new FileTagView(Combine(local.Ai, local.Wrong, local.Manual, local.Records, tags, id), ServerView.Known);
        }
        catch (ServerAuthException e)
        {
            return new FileTagView(Combine(local.Ai, local.Wrong, local.Manual, local.Records, null), ServerView.TokenRejected, e.Message);
        }
        catch (Exception e) when (IsServerFailure(e) && !ct.IsCancellationRequested)
        {
            return new FileTagView(Combine(local.Ai, local.Wrong, local.Manual, local.Records, null), ServerView.Unreachable, e.Message);
        }
    }

    /// <summary>
    /// Adds the user's tag (already normalised and valid) and uploads it as manual tag right away; without a server or
    /// when the upload fails it stays pending (<see cref="SyncPendingAsync"/>). Also over a tag the user once deleted in
    /// Nextcloud: adding it here again is an explicit wish.
    /// </summary>
    public async Task<(AddOutcome Outcome, string? Error)> AddAsync(CatalogFile file, string tag, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!Vocabulary.IsValidTag(tag))
        {
            throw new ArgumentException("not a valid tag", nameof(tag));
        }
        using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
        var local = Local(file);
        long? id = null;
        IReadOnlyList<TagEntry>? onServer = null;
        string? error = null;
        if (server is not null)
        {
            try
            {
                id = await ResolveAsync(file, ct).ConfigureAwait(false);
                onServer = id is null ? null : (await server.QueryAsync([id.Value], ct).ConfigureAwait(false)).GetValueOrDefault(id.Value) ?? [];
            }
            catch (Exception e) when (IsServerFailure(e) && !ct.IsCancellationRequested)
            {
                (id, error) = (null, e.Message);
            }
        }
        // "already there" = what the page shows for this file (also a tag set in Nextcloud)
        if (Combine(local.Ai, local.Wrong, local.Manual, local.Records, onServer, id).Any(t => Tags.Equals(t.Tag, tag)))
        {
            return (AddOutcome.AlreadyThere, null);
        }
        foreach (var gone in local.Records.Where(r => Tags.Equals(r.Tag, tag)))
        {
            catalog.ForgetUpload(file.Id, gone.Tag); // deleted in Nextcloud earlier (or not there any more): the user wants it again
        }
        catalog.SetMissing(file.Id, local.Manual.FirstOrDefault(t => Tags.Equals(t, tag)) ?? tag, true, now);
        if (server is null || id is null)
        {
            return (AddOutcome.Pending, error);
        }
        try
        {
            var r = (await server.ApplyAsync([new TagChange(id.Value, [tag], [])], TagSource.Manual, ct).ConfigureAwait(false)) is [var first, ..] ? first : default;
            if (r.ValueKind != JsonValueKind.Object || r.TryGetProperty("error", out _))
            {
                return (AddOutcome.Pending, null);
            }
            // added, or already a manual tag there: either way the file has it as the user asked
            catalog.RecordUpload(file.Id, tag, TagSource.Manual, id.Value, now);
            return (AddOutcome.Uploaded, null);
        }
        catch (Exception e) when (IsServerFailure(e) && !ct.IsCancellationRequested)
        {
            return (AddOutcome.Pending, e.Message);
        }
    }

    /// <summary>Removes a tag this program set (see the class comment); anything else is refused.</summary>
    public async Task<(RemoveOutcome Outcome, string? Error)> RemoveAsync(CatalogFile file, string tag, DateTimeOffset now, CancellationToken ct = default)
    {
        using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
        var local = Local(file);
        var rec = local.Records.FirstOrDefault(r => !r.Gone && Tags.Equals(r.Tag, tag));
        var manual = local.Manual.FirstOrDefault(t => Tags.Equals(t, tag));
        var ai = local.Ai.FirstOrDefault(t => Tags.Equals(t, tag) && !local.Wrong.Contains(t));
        if (rec is not null)
        {
            // removed with the source we set it: with "ai" the server leaves a tag the user took over in Nextcloud alone
            var (ok, error) = await RemoveOnServerAsync(rec, rec.Source, ct).ConfigureAwait(false);
            if (ok is null && error == "not_accessible")
            {
                // the record points at an earlier server file of this path (new id) - nothing of
                // ours is on the current one; drop the record and remove the tag locally (below)
                catalog.ForgetUpload(file.Id, rec.Tag);
            }
            else
            {
                if (ok is null)
                {
                    return (RemoveOutcome.Failed, error);
                }
                if (manual is not null)
                {
                    catalog.SetMissing(file.Id, manual, false, now);
                }
                if (ok == false)
                {
                    catalog.MarkUploadGone(file.Id, rec.Tag, now); // the user's tag now: never again as AI tag
                    return (RemoveOutcome.TakenOver, null);
                }
                catalog.ForgetUpload(file.Id, rec.Tag);
                if (rec.Source == TagSource.Ai)
                {
                    catalog.SetWrong(file.Id, ai ?? rec.Tag, true, now); // rejected for this file: never uploaded again
                }
                return (RemoveOutcome.Removed, null);
            }
        }
        if (manual is not null)
        {
            catalog.SetMissing(file.Id, manual, false, now); // pending, never on the server
            return (RemoveOutcome.Removed, null);
        }
        if (ai is not null)
        {
            catalog.SetWrong(file.Id, ai, true, now);
            return (RemoveOutcome.NotUploaded, null);
        }
        return (RemoveOutcome.NotOurs, null);
    }

    /// <summary>
    /// The sentence of the models <paramref name="text"/> of <paramref name="file"/> is wrong (page "Dateien", like removing
    /// a tag there): where the server holds this very sentence of this app it comes off at once, and only then is the mark
    /// stored - without the server's answer nothing changes (<see cref="RemoveOutcome.Failed"/>). Not on the server: only
    /// the mark (<see cref="RemoveOutcome.NotUploaded"/>). The mark keeps the sentence from ever going up for this file.
    /// The user's own sentence on the server is never touched.
    /// </summary>
    public async Task<(RemoveOutcome Outcome, string? Error)> MarkDescriptionWrongAsync(CatalogFile file, string text, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
        var ours = catalog.DescriptionUploads([file.Id]).TryGetValue(file.Id, out var sent) && sent.Hash == ImageText.Hash(text)
                   && !catalog.OwnDescriptionUploads([file.Id]).Contains(file.Id);
        if (ours)
        {
            if (server is null)
            {
                return (RemoveOutcome.Failed, "no token");
            }
            try
            {
                var result = server.DescriptionsSupported
                    ? (await server.ApplyDescriptionsAsync([new TextChange(sent.FileId, "")], ct).ConfigureAwait(false)).GetValueOrDefault(sent.FileId)
                    : null;
                if (result is not ("removed" or "unchanged" or "not_accessible"))
                {
                    return (RemoveOutcome.Failed, result ?? "descriptions not supported");
                }
            }
            catch (Exception e) when ((IsServerFailure(e) || e is DescriptionsNotSupportedException) && !ct.IsCancellationRequested)
            {
                return (RemoveOutcome.Failed, e.Message);
            }
            catalog.ForgetDescriptionUpload(file.Id);
        }
        catalog.SetDescriptionReview(file.Id, text, true, now);
        return (ours ? RemoveOutcome.Removed : RemoveOutcome.NotUploaded, null);
    }

    /// <summary>
    /// Manual tags not on the server yet (any file), uploaded now; files not on the server stay pending. Then the AI tags
    /// and the sentences the user marked wrong in a checked file (<see cref="Catalog.PendingWrongUploads"/>,
    /// <see cref="Catalog.PendingWrongDescriptions"/>) come off.
    /// </summary>
    public async Task<ManualSyncSummary> SyncPendingAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
        var pending = catalog.PendingManualTags();
        var uploaded = pending.Count == 0 ? 0 : await UploadManualAsync(pending, now, ct).ConfigureAwait(false);
        var wrong = catalog.PendingWrongUploads();
        var removed = wrong.Count == 0 ? 0 : await RemoveWrongAsync(wrong, now, ct).ConfigureAwait(false);
        var sentences = catalog.PendingWrongDescriptions();
        var (sentencesRemoved, sentencesLeft) = sentences.Count == 0 ? (0, 0) : await RemoveWrongDescriptionsAsync(sentences, ct).ConfigureAwait(false);
        var ownSentences = RemoveDescriptions ? catalog.AllDescriptionUploads() : [];
        var (sentencesCleared, sentencesUncleared) = ownSentences.Count == 0 ? (0, 0)
            : await ClearOwnAsync(ownSentences, server.DescriptionsSupported, c => server!.ApplyDescriptionsAsync(c, ct), catalog.ForgetDescriptionUpload)
                .ConfigureAwait(false);
        var ownTexts = RemoveTexts ? catalog.AllTextUploads() : [];
        var (textsCleared, textsUncleared) = ownTexts.Count == 0 ? (0, 0)
            : await ClearOwnAsync(ownTexts, server.TextsSupported, c => server!.ApplyTextsAsync(c, ct), catalog.ForgetTextUpload).ConfigureAwait(false);
        var (ownDone, ownLeft, ownTooOld) = SendOwnDescriptions ? await SyncOwnDescriptionsAsync(now, ct).ConfigureAwait(false) : (0, 0, false);
        return new ManualSyncSummary(uploaded, pending.Count - uploaded, removed, wrong.Count == 0 ? 0 : catalog.PendingWrongCount(),
            sentencesRemoved, sentencesLeft)
        {
            DescriptionsCleared = sentencesCleared,
            TextsCleared = textsCleared,
            ClearsPending = sentencesUncleared + textsUncleared,
            OwnDescriptions = ownDone,
            OwnDescriptionsPending = ownLeft,
            OwnDescriptionsNeedServerApp = ownTooOld,
        };
    }

    /// <summary>
    /// The descriptions are on: the user's own sentences go to the server at once, as the user's own, and taken back ones
    /// come off (<see cref="Catalog.PendingOwnDescriptions"/>, <see cref="Catalog.PendingOwnDescriptionRemovals"/>).
    /// </summary>
    public bool SendOwnDescriptions { get; init; }

    /// <summary>
    /// Sends the user's own sentences not on the server yet (source "manual") and removes the taken back ones. Waits
    /// without a server app that knows whose a sentence is, for files not on the server yet and on any other answer.
    /// </summary>
    private async Task<(int Done, int Pending, bool TooOld)> SyncOwnDescriptionsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var send = catalog.PendingOwnDescriptions();
        var remove = catalog.PendingOwnDescriptionRemovals();
        if (send.Count + remove.Count == 0)
        {
            return (0, 0, false);
        }
        if (!server!.DescriptionsSupported || !await server.DescriptionSourcesSupportedAsync(ct).ConfigureAwait(false))
        {
            return (0, send.Count + remove.Count, true);
        }
        var files = catalog.FilesById(send.Select(s => s.File)).ToDictionary(f => f.Id);
        var resolved = files.Count == 0 ? new Dictionary<string, RemoteFile?>()
            : await server.ResolveAsync(files.Values.Select(f => f.RemotePath).Distinct(StringComparer.Ordinal), ct).ConfigureAwait(false);
        // one change per server file: (local file, change)
        var changes = new Dictionary<long, (long File, TextChange Change)>();
        foreach (var (file, text) in send)
        {
            if (files.TryGetValue(file, out var f) && resolved.GetValueOrDefault(f.RemotePath) is { } rf)
            {
                changes.TryAdd(rf.Id, (file, new TextChange(rf.Id, text, TextChange.Manual)));
            }
        }
        foreach (var (file, fileId) in remove)
        {
            changes.TryAdd(fileId, (file, new TextChange(fileId, "", TextChange.Manual)));
        }
        var done = 0;
        foreach (var block in changes.Values.Chunk(ServerClient.MaxTexts))
        {
            IReadOnlyDictionary<long, string> results;
            try
            {
                results = await server.ApplyDescriptionsAsync([.. block.Select(b => b.Change)], ct).ConfigureAwait(false);
            }
            catch (DescriptionsNotSupportedException)
            {
                return (done, catalog.PendingOwnDescriptionCount(), true);
            }
            foreach (var (file, change) in block)
            {
                var result = results.GetValueOrDefault(change.FileId);
                if (change.Text.Length > 0 && result is "stored" or "unchanged")
                {
                    catalog.RecordDescriptionUpload(file, change.FileId, ImageText.Hash(change.Text), now, own: true);
                    done += result == "stored" ? 1 : 0;
                }
                else if (change.Text.Length == 0 && result is "removed" or "unchanged" or "not_accessible")
                {
                    catalog.ForgetDescriptionUpload(file);
                    done += result == "removed" ? 1 : 0;
                }
            }
        }
        return (done, catalog.PendingOwnDescriptionCount(), false);
    }

    /// <summary>
    /// Takes sentences marked wrong off the server ("" = remove ours). Removed, or none of ours there any more: the record
    /// goes, the mark stays - the sentence is never sent again. A server file that is gone: nothing of ours on the current
    /// one, the record goes. A server app without descriptions or any other answer: pending, tried again later.
    /// </summary>
    private async Task<(int Removed, int Pending)> RemoveWrongDescriptionsAsync(IReadOnlyList<(long File, long FileId)> wrong, CancellationToken ct)
    {
        if (!server!.DescriptionsSupported)
        {
            return (0, wrong.Count);
        }
        var removed = 0;
        foreach (var block in wrong.Chunk(ServerClient.MaxTexts))
        {
            IReadOnlyDictionary<long, string> results;
            try
            {
                results = await server.ApplyDescriptionsAsync([.. block.Select(w => w.FileId).Distinct().Select(id => new TextChange(id, ""))], ct)
                    .ConfigureAwait(false);
            }
            catch (DescriptionsNotSupportedException)
            {
                return (removed, catalog.PendingWrongDescriptionCount()); // no descriptions on this server: tried again later
            }
            foreach (var (file, fileId) in block)
            {
                var result = results.GetValueOrDefault(fileId);
                if (result is "removed" or "unchanged" or "not_accessible")
                {
                    catalog.ForgetDescriptionUpload(file);
                    removed += result == "removed" ? 1 : 0;
                }
            }
        }
        return (removed, catalog.PendingWrongDescriptionCount());
    }

    /// <summary>
    /// The descriptions were switched off with "remove" (<see cref="ContentSwitch.Remove"/>): every sentence this app put
    /// on the server is taken off at the next synchronisation.
    /// </summary>
    public bool RemoveDescriptions { get; init; }

    /// <summary>The image texts were switched off with "remove": every text this app put on the server is taken off.</summary>
    public bool RemoveTexts { get; init; }

    /// <summary>Sentences and texts this app put on the server that a switch "remove" still has to take off.</summary>
    public static int PendingClears(Catalog catalog, bool removeDescriptions, bool removeTexts)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return (removeDescriptions ? AiTagRemoval.CountDescriptions(catalog) : 0) + (removeTexts ? AiTagRemoval.Count(catalog).Texts : 0);
    }

    /// <summary>
    /// Takes the given sentences or texts of this app off the server ("" = remove ours). Removed, not there any more or
    /// the server file not reachable: the record goes. A server app without the endpoint or any other answer: pending.
    /// </summary>
    private static async Task<(int Removed, int Pending)> ClearOwnAsync(IReadOnlyList<(long File, long FileId)> own, bool supported,
        Func<IReadOnlyList<TextChange>, Task<IReadOnlyDictionary<long, string>>> apply, Action<long> forget)
    {
        var blocks = own.GroupBy(o => o.FileId).Chunk(ServerClient.MaxTexts).ToList(); // one change per server file
        if (!supported)
        {
            return (0, blocks.Sum(b => b.Length));
        }
        var removed = 0;
        var pending = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            IReadOnlyDictionary<long, string> results;
            try
            {
                results = await apply([.. blocks[i].Select(g => new TextChange(g.Key, ""))]).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TextsNotSupportedException or DescriptionsNotSupportedException)
            {
                return (removed, pending + blocks.Skip(i).Sum(b => b.Length)); // tried again later
            }
            foreach (var g in blocks[i])
            {
                var result = results.GetValueOrDefault(g.Key);
                if (result is "removed" or "unchanged" or "not_accessible")
                {
                    foreach (var (file, _) in g)
                    {
                        forget(file);
                    }
                    removed += result == "removed" ? 1 : 0;
                }
                else
                {
                    pending++;
                }
            }
        }
        return (removed, pending);
    }

    private async Task<int> UploadManualAsync(IReadOnlyList<(CatalogFile File, string Tag)> pending, DateTimeOffset now, CancellationToken ct)
    {
        var byFile = pending.GroupBy(p => p.File.Id).ToDictionary(g => g.Key, g => (g.First().File, Tags: g.Select(p => p.Tag).ToList()));
        var resolved = await server!.ResolveAsync(byFile.Values.Select(v => v.File.RemotePath).Distinct(StringComparer.Ordinal), ct).ConfigureAwait(false);
        var changes = new List<(long Local, TagChange Change)>();
        foreach (var (localId, (file, tags)) in byFile)
        {
            if (resolved.GetValueOrDefault(file.RemotePath) is { } rf)
            {
                changes.Add((localId, new TagChange(rf.Id, [.. tags.Take(ServerTagLimit)], [])));
            }
        }
        var uploaded = 0;
        if (changes.Count > 0)
        {
            var byServerId = changes.GroupBy(c => c.Change.FileId).ToDictionary(g => g.Key, g => g.First());
            foreach (var r in await server.ApplyAsync([.. byServerId.Values.Select(c => c.Change)], TagSource.Manual, ct).ConfigureAwait(false))
            {
                if (r.ValueKind != JsonValueKind.Object || r.TryGetProperty("error", out _)
                    || !byServerId.TryGetValue(r.GetProperty("fileId").GetInt64(), out var c))
                {
                    continue;
                }
                var done = Echoed(r, "added").Concat(Echoed(r, "unchanged")).ToHashSet(Tags);
                foreach (var t in c.Change.Add.Where(done.Contains))
                {
                    catalog.RecordUpload(c.Local, t, TagSource.Manual, c.Change.FileId, now);
                    uploaded++;
                }
            }
        }
        return uploaded;
    }

    /// <summary>
    /// Takes AI tags marked wrong off the server, with source "ai" on the server file recorded at upload time (the server
    /// never takes a manual tag off this way). Removed: the record goes, the mark stays - never uploaded again for this
    /// file. Unchanged (the user took it over or deleted it in Nextcloud): the user's now, never again as AI tag. A server
    /// file that is gone: nothing of ours on the current one, the record goes. Other errors: pending.
    /// </summary>
    private async Task<int> RemoveWrongAsync(IReadOnlyList<UploadRecord> wrong, DateTimeOffset now, CancellationToken ct)
    {
        var removed = 0;
        foreach (var block in wrong.GroupBy(u => u.FileId).Chunk(ServerClient.MaxChanges))
        {
            var mine = block.ToDictionary(g => g.Key, g => g.ToList());
            var changes = block.Select(g => new TagChange(g.Key, [], [.. g.Select(u => u.Tag).Distinct(Tags).Take(ServerTagLimit)])).ToList();
            foreach (var r in await server!.ApplyAsync(changes, TagSource.Ai, ct).ConfigureAwait(false))
            {
                if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("fileId", out var id) || !mine.TryGetValue(id.GetInt64(), out var records))
                {
                    continue;
                }
                if (r.TryGetProperty("error", out var error))
                {
                    if (error.GetString() == "not_accessible")
                    {
                        foreach (var u in records)
                        {
                            catalog.ForgetUpload(u.File, u.Tag);
                        }
                    }
                    continue;
                }
                var gone = Echoed(r, "removed").ToHashSet(Tags);
                var kept = Echoed(r, "unchanged").ToHashSet(Tags);
                foreach (var u in records)
                {
                    if (gone.Contains(u.Tag))
                    {
                        catalog.ForgetUpload(u.File, u.Tag);
                        removed++;
                    }
                    else if (kept.Contains(u.Tag))
                    {
                        catalog.MarkUploadGone(u.File, u.Tag, now);
                    }
                }
            }
        }
        return removed;
    }

    /// <summary>The server's limit of tags per file and request.</summary>
    public const int ServerTagLimit = 50;

    /// <summary>The failures of a server request that leave everything as it was (the caller shows or logs them).</summary>
    public static bool IsServerFailure(Exception e) =>
        e is ServerApiException or HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or JsonException or KeyNotFoundException;

    private sealed record LocalFacts(IReadOnlyList<string> Ai, IReadOnlySet<string> Wrong, IReadOnlyList<string> Manual, IReadOnlyList<UploadRecord> Records);

    private LocalFacts Local(CatalogFile file)
    {
        long[] id = [file.Id];
        var ai = catalog.Results(id).GetValueOrDefault(file.Id)?.Tags ?? [];
        var wrong = catalog.WrongTags(id).GetValueOrDefault(file.Id) ?? new HashSet<string>();
        var manual = catalog.MissingTags(id).GetValueOrDefault(file.Id) ?? new HashSet<string>();
        return new LocalFacts(ai, wrong, [.. manual], catalog.Uploads(id));
    }

    private async Task<long?> ResolveAsync(CatalogFile file, CancellationToken ct) =>
        (await server!.ResolveAsync([file.RemotePath], ct).ConfigureAwait(false)).GetValueOrDefault(file.RemotePath)?.Id;

    /// <summary>true = removed (or no longer there), false = still there but not removable with this source (taken over), null = failed.</summary>
    private async Task<(bool? Ok, string? Error)> RemoveOnServerAsync(UploadRecord rec, TagSource source, CancellationToken ct)
    {
        if (server is null)
        {
            return (null, null);
        }
        try
        {
            var r = (await server.ApplyAsync([new TagChange(rec.FileId, [], [rec.Tag])], source, ct).ConfigureAwait(false)) is [var first, ..] ? first : default;
            if (r.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }
            if (r.TryGetProperty("error", out var error))
            {
                return (null, error.GetString());
            }
            if (Echoed(r, "removed").Contains(rec.Tag, Tags))
            {
                return (true, null);
            }
            if (source == TagSource.Manual)
            {
                return (true, null); // "unchanged" with source manual: the tag is not there any more
            }
            // source ai and unchanged: a manual tag now (taken over) or already gone - only the query tells
            var now = (await server.QueryAsync([rec.FileId], ct).ConfigureAwait(false)).GetValueOrDefault(rec.FileId) ?? [];
            return (!now.Any(t => Tags.Equals(t.Tag, rec.Tag)), null);
        }
        catch (Exception e) when (IsServerFailure(e) && !ct.IsCancellationRequested)
        {
            return (null, e.Message);
        }
    }

    private static IEnumerable<string> Echoed(JsonElement r, string name) =>
        r.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0)
            : [];
}

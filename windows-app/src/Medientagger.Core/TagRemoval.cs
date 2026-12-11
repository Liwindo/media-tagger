namespace Medientagger.Core;

/// <summary>
/// What "Alle KI-Tags entfernen" did. <see cref="Kept"/>: tags that were no longer AI tags on the server (the user took
/// them over as manual tags or deleted them) - left alone and never uploaded again for that file.
/// <see cref="NotAccessible"/>: server files that are gone or no longer accessible - their records stay, a later call
/// tries again. <see cref="Texts"/>: image texts removed (server app 0.4.0+); <see cref="TextsUnsupported"/>: the server
/// app has no text endpoint (then it holds no texts of ours either). <see cref="Descriptions"/> and
/// <see cref="DescriptionsUnsupported"/>: the same for the descriptions (server app 0.6.0+).
/// </summary>
public sealed record RemovalSummary(int Files, int Removed, int Kept, int NotAccessible, int Errors, int Texts = 0, bool TextsUnsupported = false)
{
    public int Descriptions { get; init; }

    public bool DescriptionsUnsupported { get; init; }
}

/// <summary>
/// "Alle KI-Tags entfernen" (confirm first, manual tags stay): takes every AI tag this
/// program put on the server according to the local database (table <c>uploads</c>) off the server again. Manual tags
/// are never touched - the server removes with source "ai" only AI tags, so a tag the user took over stays; tags the
/// program uploaded as manual (entered as missing in the review) are the user's and are not even sent. Works on the
/// server file ids recorded at upload time (independent of renamed or moved paths). Resumable: every answered block is
/// recorded locally at once, a second call only sends what is left. The image texts and descriptions the program
/// uploaded (tables <c>text_uploads</c>, <c>description_uploads</c>) are AI output too and are removed as well.
/// </summary>
public sealed class AiTagRemoval(Catalog catalog, ITagServer server)
{
    /// <summary>Files per request (the server's limit).</summary>
    public const int BlockSize = ServerClient.MaxChanges;

    private static readonly StringComparer Tags = StringComparer.OrdinalIgnoreCase; // the server compares lower-cased tags

    /// <summary>
    /// AI tags this program uploaded and still counts as on the server, on how many server files, and its image texts
    /// there (local, no request).
    /// </summary>
    public static (int Tags, int Files, int Texts) Count(Catalog catalog)
    {
        var mine = catalog.AiUploads();
        return (mine.Count, mine.Select(u => u.FileId).Distinct().Count(), catalog.AllTextUploads().Select(t => t.FileId).Distinct().Count());
    }

    /// <summary>Descriptions this program uploaded and still counts as on the server, per server file (local, no request).</summary>
    public static int CountDescriptions(Catalog catalog) => catalog.AllDescriptionUploads().Select(t => t.FileId).Distinct().Count();

    public async Task<RemovalSummary> RemoveAllAsync(DateTimeOffset now, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        var byFileId = catalog.AiUploads().GroupBy(u => u.FileId).ToList();
        // several local files can point at one server file (renamed/moved): one change per server file
        var texts = catalog.AllTextUploads().GroupBy(t => t.FileId).ToList();
        var descriptions = catalog.AllDescriptionUploads().GroupBy(t => t.FileId).ToList();
        var total = byFileId.Count + texts.Count + descriptions.Count;
        int files = 0, removed = 0, kept = 0, notAccessible = 0, errors = 0, done = 0;
        progress?.Report((0, total));
        foreach (var block in byFileId.Chunk(BlockSize))
        {
            ct.ThrowIfCancellationRequested();
            using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false); // no change on the files page in between
            var mine = block.ToDictionary(g => g.Key, g => g.ToList());
            var changes = block.Select(g => new TagChange(g.Key, [], [.. g.Select(u => u.Tag).Distinct(Tags)])).ToList();
            foreach (var r in await server.ApplyAsync(changes, TagSource.Ai, ct).ConfigureAwait(false))
            {
                if (!mine.TryGetValue(r.GetProperty("fileId").GetInt64(), out var records))
                {
                    errors++; // an answer for a file we did not ask about
                    continue;
                }
                if (r.TryGetProperty("error", out var error))
                {
                    if (error.GetString() == "not_accessible")
                    {
                        notAccessible++;
                    }
                    else
                    {
                        errors++;
                    }
                    continue;
                }
                var gone = Strings(r, "removed").ToHashSet(Tags);
                var left = Strings(r, "unchanged").ToHashSet(Tags);
                foreach (var u in records)
                {
                    if (gone.Contains(u.Tag))
                    {
                        catalog.ForgetUpload(u.File, u.Tag); // ours, removed - a later run may upload it again
                    }
                    else if (left.Contains(u.Tag))
                    {
                        catalog.MarkUploadGone(u.File, u.Tag, now); // the user's now (taken over or deleted): never again as AI tag
                    }
                }
                removed += gone.Count;
                kept += left.Count;
                files += gone.Count > 0 ? 1 : 0;
            }
            done += block.Length;
            progress?.Report((done, total));
        }

        // Image texts, then descriptions: an older server app without the endpoint holds none of ours; the records stay
        // for a later try
        async Task<(int Removed, bool Unsupported)> ClearAsync(List<IGrouping<long, (long File, long FileId)>> uploads,
            Func<IReadOnlyList<TextChange>, Task<IReadOnlyDictionary<long, string>>> apply, Action<long> forget)
        {
            var cleared = 0;
            foreach (var block in uploads.Chunk(ServerClient.MaxTexts))
            {
                ct.ThrowIfCancellationRequested();
                using var gate = await TagServerLock.EnterAsync(ct).ConfigureAwait(false);
                var local = block.ToDictionary(g => g.Key, g => g.Select(t => t.File).ToList());
                IReadOnlyDictionary<long, string> results;
                try
                {
                    results = await apply([.. block.Select(g => new TextChange(g.Key, ""))]).ConfigureAwait(false);
                }
                catch (Exception e) when (e is TextsNotSupportedException or DescriptionsNotSupportedException)
                {
                    return (cleared, true);
                }
                foreach (var (fileId, result) in results)
                {
                    if (!local.TryGetValue(fileId, out var localFiles))
                    {
                        errors++;
                    }
                    else if (result is "removed" or "unchanged")
                    {
                        foreach (var file in localFiles)
                        {
                            forget(file); // gone from the server (unchanged: was not there any more)
                        }
                        cleared += result == "removed" ? 1 : 0;
                    }
                    else if (result == "not_accessible")
                    {
                        notAccessible++;
                    }
                    else
                    {
                        errors++;
                    }
                }
                done += block.Length;
                progress?.Report((done, total));
            }
            return (cleared, false);
        }

        var (textsRemoved, textsUnsupported) = await ClearAsync(texts, c => server.ApplyTextsAsync(c, ct), catalog.ForgetTextUpload).ConfigureAwait(false);
        var (descriptionsRemoved, descriptionsUnsupported) =
            await ClearAsync(descriptions, c => server.ApplyDescriptionsAsync(c, ct), catalog.ForgetDescriptionUpload).ConfigureAwait(false);
        return new RemovalSummary(files, removed, kept, notAccessible, errors, textsRemoved, textsUnsupported)
        {
            Descriptions = descriptionsRemoved,
            DescriptionsUnsupported = descriptionsUnsupported,
        };
    }

    private static IEnumerable<string> Strings(System.Text.Json.JsonElement r, string name) =>
        r.TryGetProperty(name, out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0)
            : [];
}

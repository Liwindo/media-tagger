namespace Medientagger.Core;

/// <summary>
/// A file renamed or moved in the sync folder is recognised instead of being
/// analysed again as a new file. The catalog is keyed by server path, so a scan sees a missing row and a new one; they
/// are merged only when size, modification time and extension match AND the server resolves the new path to a file id
/// that our upload records hold for the old row (Nextcloud keeps the file id on a move). Without a server answer
/// nothing is merged - the file is analysed as new, as before. Runs at the start of a full run, after the scan.
/// </summary>
public static class MovedFiles
{
    /// <summary>Number of files relinked. Never throws for server failures (logged; the run goes on).</summary>
    public static async Task<int> RelinkAsync(Catalog catalog, ITagServer server, DateTimeOffset now, AppLog log, CancellationToken ct = default)
    {
        var candidates = catalog.MoveCandidates();
        if (candidates.Count == 0)
        {
            return 0;
        }
        IReadOnlyDictionary<string, RemoteFile?> resolved;
        try
        {
            resolved = await server.ResolveAsync(candidates.Select(c => c.NewPath).Distinct(StringComparer.Ordinal), ct).ConfigureAwait(false);
        }
        // also an unexpected answer: it must not end the run before the analysis
        catch (Exception e) when (e is ServerApiException or HttpRequestException or OperationCanceledException
                                       or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested)
            {
                log.Warn("Scan", $"Renamed or moved files could not be checked with the server, they are analysed as new: {e.Message}");
            }
            return 0;
        }

        // a pair counts only when the server confirms it, and only one-to-one (two copies of a file are told apart by the id)
        var confirmed = candidates
            .Where(c => resolved.TryGetValue(c.NewPath, out var rf) && rf is not null && c.ServerIds.Contains(rf.Id))
            .ToList();
        var unique = confirmed
            .Where(c => confirmed.Count(x => x.NewId == c.NewId) == 1 && confirmed.Count(x => x.OldId == c.OldId) == 1)
            .ToList();

        var relinked = 0;
        // no change on the "Dateien" page while rows are merged (it may add an own tag to the new row)
        using (await TagServerLock.EnterAsync(ct).ConfigureAwait(false))
        {
            foreach (var c in unique)
            {
                if (catalog.RelinkMoved(c.OldId, c.NewId, now))
                {
                    relinked++;
                }
            }
        }
        if (relinked > 0 || unique.Count > 0)
        {
            log.Info("Scan", $"{relinked} renamed or moved file{(relinked == 1 ? "" : "s")} recognised (same server file), kept with their analysis" +
                             (unique.Count > relinked ? $"; {unique.Count - relinked} left as new (data of their own)" : ""));
        }
        return relinked;
    }
}

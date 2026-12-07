namespace Medientagger.Core;

/// <summary>Figures of the review view's option "all analysed files": checked of all shown, tags marked wrong, tags added.</summary>
public sealed record CheckStats(int Checked, int Files, int Wrong, int Added);

/// <summary>
/// The review view's option "all analysed files" (the sample stays the default): every analysed file
/// of the folder selection - also those without a tag, to add missing ones - filtered by folder and by term. Going
/// through them is no review of a trial round: "checked" lives in its own table (<see cref="Catalog.MarkChecked"/>) and
/// the measured error rate never looks at it. Marks and tags entered as missing are the same as in the sample (one set
/// per file): a wrong tag is wrong wherever the user says so.
/// </summary>
public static class ReviewScope
{
    private static readonly StringComparer Tags = StringComparer.OrdinalIgnoreCase; // the server compares lower-cased tags

    /// <summary>
    /// The analysed ones of <paramref name="files"/> as review items, in path order, with "reviewed" = checked after the
    /// current analysis. No "seen" tags and no hint on a kept release: both belong to the sample.
    /// </summary>
    public static IReadOnlyList<ReviewItem> Items(Catalog catalog, IReadOnlyList<CatalogFile> files)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var done = catalog.CheckedFiles();
        return [.. catalog.ReviewItems(files).Select(i => i with { Reviewed = done.Contains(i.File.Id), Seen = new HashSet<string>(), Held = false })];
    }

    /// <summary>Every folder that holds an item, with its parent folders, and how many items lie in it or below; in path order.</summary>
    public static IReadOnlyList<(string Folder, int Files)> Folders(IEnumerable<ReviewItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in items.Select(i => i.File.RemotePath))
        {
            for (var cut = path.LastIndexOf('/'); cut > 0; cut = path.LastIndexOf('/', cut - 1))
            {
                var folder = path[..cut];
                counts[folder] = counts.GetValueOrDefault(folder) + 1;
            }
        }
        return [.. counts.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (k.Key, k.Value))];
    }

    /// <summary>Every tag of the items - the AI's and those entered as missing - and how many items carry it; alphabetical.</summary>
    public static IReadOnlyList<(string Term, int Files)> Terms(IEnumerable<ReviewItem> items)
    {
        var counts = new Dictionary<string, (string Term, int Files)>(Tags);
        foreach (var i in items)
        {
            foreach (var t in i.Result.Tags.Concat(i.Missing).Distinct(Tags))
            {
                counts[t] = counts.TryGetValue(t, out var c) ? (c.Term, c.Files + 1) : (t, 1);
            }
        }
        return [.. counts.Values.OrderBy(t => t.Term, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The items in <paramref name="folder"/> or below it (null: every folder) that carry <paramref name="term"/> as tag
    /// of the AI - also one marked wrong - or as tag entered as missing (null: every item, also those without a tag).
    /// </summary>
    public static IReadOnlyList<ReviewItem> Filter(IEnumerable<ReviewItem> items, string? folder, string? term) =>
        [.. items.Where(i => (folder is null || i.File.RemotePath.StartsWith(folder + "/", StringComparison.Ordinal))
                             && (term is null || i.Result.Tags.Contains(term, Tags) || i.Missing.Contains(term, Tags)))];

    /// <summary>The figures over <paramref name="items"/> (their "reviewed" = checked, see <see cref="Items"/>).</summary>
    public static CheckStats Stats(IReadOnlyCollection<ReviewItem> items) => new(
        items.Count(i => i.Reviewed), items.Count, items.Sum(i => i.Result.Tags.Count(i.Wrong.Contains)), items.Sum(i => i.Missing.Count));
}

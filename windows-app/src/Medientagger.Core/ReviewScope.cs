namespace Medientagger.Core;

/// <summary>Figures of the review view's option "all analysed files": checked of all shown, tags marked wrong, tags added.</summary>
public sealed record CheckStats(int Checked, int Files, int Wrong, int Added);

/// <summary>
/// The review view's option "all analysed files" (the sample stays the default): every analysed file
/// of the folder selection - also those without a tag, to add missing ones - filtered by folder, by term and by free
/// words (<see cref="Search"/>). Going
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
        var items = catalog.ReviewItems(files);
        var gone = catalog.Uploads(items.Select(i => i.File.Id)).Where(u => u.Gone && u.Source == TagSource.Ai)
            .GroupBy(u => u.File).ToDictionary(g => g.Key, g => (IReadOnlySet<string>)g.Select(u => u.Tag).ToHashSet(Tags));
        return [.. items.Select(i => i with
        {
            Reviewed = done.Contains(i.File.Id), Seen = new HashSet<string>(), Held = false,
            Gone = gone.GetValueOrDefault(i.File.Id) ?? new HashSet<string>(),
        })];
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

    /// <summary>
    /// The items without a tag: no tag of the AI that is still live - not marked wrong, not deleted by the user in
    /// Nextcloud (<see cref="ReviewItem.Gone"/>) - and no tag added as missing. Tags set in Nextcloud or on another PC
    /// are not known here.
    /// </summary>
    public static IReadOnlyList<ReviewItem> WithoutTags(IEnumerable<ReviewItem> items) =>
        [.. items.Where(i => i.Missing.Count == 0 && !i.Result.Tags.Any(t => !i.Wrong.Contains(t, Tags) && !i.Gone.Contains(t, Tags)))];

    /// <summary>The words of a search text, split at white space (none: every file).</summary>
    public static IReadOnlyList<string> Words(string? text) => text?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>
    /// The items that hold every one of <paramref name="words"/> in their path, a tag (the AI's - also one marked wrong -
    /// or one added as missing) or their sentence (<paramref name="sentences"/>), letter case ignored; no word: every item.
    /// The rule of the search on the page "Dateien", plus the sentence.
    /// </summary>
    public static IReadOnlyList<ReviewItem> Search(IEnumerable<ReviewItem> items, IReadOnlyDictionary<long, string> sentences, IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(sentences);
        ArgumentNullException.ThrowIfNull(words);
        if (words.Count == 0)
        {
            return [.. items];
        }
        return [.. items.Where(i =>
        {
            // one line per part: a word never contains white space, so it cannot match across two parts
            var key = string.Join('\n', i.Result.Tags.Concat(i.Missing).Prepend(i.File.RemotePath).Append(sentences.GetValueOrDefault(i.File.Id) ?? ""));
            return words.All(w => key.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        })];
    }

    /// <summary>
    /// The order of the option in the review view: files not checked yet first, otherwise random. The place of a file
    /// comes from <paramref name="seed"/> (one per program start) and its id alone, so a filter keeps the order of the
    /// files it lets through, and the same seed gives the same order.
    /// </summary>
    public static IReadOnlyList<T> Shuffled<T>(IEnumerable<T> items, Func<T, long> id, Func<T, bool> done, ulong seed) =>
        [.. items.OrderBy(done).ThenBy(i => Mix(seed ^ (ulong)id(i))).ThenBy(id)];

    /// <summary>SplitMix64: spreads neighbouring ids over the whole range (a place in the order, not a secret).</summary>
    private static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
        return x ^ (x >> 31);
    }

    /// <summary>The figures over <paramref name="items"/> (their "reviewed" = checked, see <see cref="Items"/>).</summary>
    public static CheckStats Stats(IReadOnlyCollection<ReviewItem> items) => new(
        items.Count(i => i.Reviewed), items.Count, items.Sum(i => i.Result.Tags.Count(i.Wrong.Contains)), items.Sum(i => i.Missing.Count));
}

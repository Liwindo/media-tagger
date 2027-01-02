using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>What a vocabulary change meant for the files already analysed.</summary>
public sealed record VocabularyChangeSummary(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, IReadOnlyList<string> Changed, int Queued)
{
    public bool Any => Added.Count + Removed.Count + Changed.Count + Queued > 0;

    /// <summary>
    /// Terms of the vocabulary last applied that are missing from the file (not blocked, not switched off) - the
    /// change is held back (nothing applied, no run) until the user accepts their removal or adds them back.
    /// </summary>
    public IReadOnlyList<string> Missing { get; init; } = [];

    public bool Held => Missing.Count > 0;
}

/// <summary>
/// Targeted re-analysis after a vocabulary change. A change of vocabulary.json no longer
/// re-analyses every file; each analysis records the vocabulary it used (fingerprint of its terms + rules), and only the
/// files a change can plausibly affect are queued - they then go through the normal, unchanged pipeline:
/// <list type="bullet">
/// <item>new franchise / celebrity / meme template: files where a model already named it (unknown names, or the term
///       itself as a candidate) - also for names approved on the approval page;</item>
/// <item>new content term: files where a model proposed the term itself, files whose description (the models', also an
///       outdated one, or the user's own) or own tags name it (<see cref="TermGaps.Mentions"/>); files without a
///       description where a model proposed any term of the same group (rejected proposals count too);</item>
/// <item>new greeting (the greetings group): files with a proposal of another greeting, and files whose text contains
///       it as whole words;</item>
/// <item>new meme topic: memes/comics with any topic candidate or the topic word in their text;</item>
/// <item>new image type: every file;</item>
/// <item>changed rules of a term (sensitive, kind, into or out of the greetings group): files where it was a candidate.
///       The other groups of content terms only order the term list: moving a term between them or renaming one changes
///       no analysis (<see cref="Fingerprint"/>);</item>
/// <item>removed term: never tagged again, accepted tags are dropped at once (the next upload removes our own AI tags
///       from the server; manual tags never) - but only once the user agreed: a term of the vocabulary last applied
///       that is missing from the file holds the whole change back (see <see cref="Apply"/>).</item>
/// <item>new alias of a name (approved under another spelling, or mapped to an existing name): files where a model
///       used that spelling; new alias of a greeting ("Good night"): files whose text contains it.</item>
/// <item>The fingerprint is taken of the vocabulary in effect: a blocked term or a switched-off area counts as removed
///       (dropped at once), allowing it again as new; an image type that is no longer tagged only loses its tag (it
///       stays recognised); switching an area on again re-analyses the files of the image types it applies to.</item>
/// </list>
/// Aliases of other terms (not names, not greetings) and the declined names do not influence an analysis and are not
/// part of the fingerprint.
/// </summary>
public static partial class VocabularyChanges
{
    private sealed record Entry(string Term, string Kind, string Group, bool Sensitive);

    private static IEnumerable<Entry> Entries(Vocabulary v) =>
        // a type that is recognised but never tagged (blocked, or image type tags switched off) is marked "notag"
        v.ImageTypes.Select(t => new Entry(t, "type", v.UntaggedTypes.Contains(t) ? NoTag : "", false))
            .Concat(v.Categories.SelectMany(c => c.Value.Select(t => new Entry(t, "content", c.Key, v.SensitiveTerms.Contains(t)))))
            .Concat(v.Franchises.Select(t => new Entry(t, "franchise", "", true)))
            .Concat(v.Celebrities.Select(t => new Entry(t, "celebrity", "", true)))
            .Concat(v.MemeTopics.Select(t => new Entry(t, "topic", "", false)))
            .Concat(v.MemeTemplates.Select(t => new Entry(t, "template", "", true)))
            // aliases of names change the analysis (a free name under that spelling is checked as the name), and so do
            // aliases of greetings (found in the text of the image); aliases of other terms only serve the review input
            .Concat(v.Aliases.Where(a => v.Franchises.Contains(a.Value) || v.Celebrities.Contains(a.Value) || v.MemeTemplates.Contains(a.Value)
                                         || v.Greetings.Contains(a.Value))
                .Select(a => new Entry(a.Key, "alias", a.Value, false)))
            // switched-off areas ("bereich:Celebrities"; ':' is never part of a tag): switching one on again re-analyses
            // the files of the image types it applies to - while it was off the models were not asked for it at all
            .Concat(v.DisabledAreas.Select(a => new Entry(AreaPrefix + a, "off", "", false)));

    private const string NoTag = "notag";
    private const string AreaPrefix = "bereich:";

    /// <summary>The image types an area applies to (files re-analysed when it is switched on again), or null.</summary>
    private static IReadOnlySet<string>? AreaTypes(string entry, Vocabulary v) =>
        Enum.TryParse<AnalysisArea>(entry[AreaPrefix.Length..], out var area) ? area switch
        {
            AnalysisArea.Celebrities => v.CelebrityTypes,
            AnalysisArea.Franchises => v.FranchiseTypes,
            AnalysisArea.Templates => new HashSet<string>(StringComparer.Ordinal) { v.MemeType },
            AnalysisArea.Topics => v.TopicTypes,
            _ => null, // greetings: found again through the text (new terms of that group); image type tags: "notag"
        } : null;

    private static string Line(Entry e) => $"{e.Kind}\t{e.Group}\t{e.Term}\t{(e.Sensitive ? 1 : 0)}";

    /// <summary>
    /// The entry as the analysis sees it: the group of a content term only counts for the greetings group (its terms are
    /// also found in the text of the image); the other groups only order the term list.
    /// </summary>
    private static Entry Compared(Entry e, string? greetingsGroup) => e.Kind == "content" && e.Group != greetingsGroup ? e with { Group = "" } : e;

    /// <summary>Canonical text of the terms, their rules and their groups (one sorted line per term) - stored to compare and to add terms back.</summary>
    public static string Snapshot(Vocabulary v) => string.Join('\n', Entries(v).Select(Line).Order(StringComparer.Ordinal));

    /// <summary>
    /// Short fingerprint of what the analysis depends on: <see cref="Snapshot"/> without the groups of content terms
    /// (<see cref="Compared"/>). Equal terms and rules = equal fingerprint; the version number and moving a term to
    /// another group do not matter.
    /// </summary>
    public static string Fingerprint(Vocabulary v) => "h" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\n', Entries(v).Select(e => Line(Compared(e, v.GreetingsGroup))).Order(StringComparer.Ordinal)))))[..16];

    private static Dictionary<string, Entry> Parse(string snapshot) =>
        snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))
            .Where(p => p.Length == 4).Select(p => new Entry(p[2], p[0], p[1], p[3] == "1"))
            .ToDictionary(e => e.Term, StringComparer.Ordinal);

    /// <summary>Kinds of entries that are terms of the file (aliases and switched-off areas are not).</summary>
    private static bool IsTerm(Entry e) => e.Kind is not ("alias" or "off");

    /// <summary>
    /// The terms of the vocabulary last applied for this tag language that the file no longer defines at all (a
    /// blocked term or one of a switched-off area is still defined - removing it is the user's own action), minus those
    /// the user accepted. Empty before anything was applied (first check after the update, or a new tag language).
    /// </summary>
    private static List<string> MissingTerms(Catalog catalog, Vocabulary vocab, string fingerprint, IReadOnlyCollection<string>? accept)
    {
        if (catalog.AppliedVocabulary(vocab.Language) is not { } applied || applied == fingerprint
            || catalog.VocabularySnapshot(applied) is not { } snapshot)
        {
            return [];
        }
        return [.. Parse(snapshot).Values.Where(e => IsTerm(e) && !vocab.DefinedTerms.Contains(e.Term) && accept?.Contains(e.Term) != true)
            .Select(e => e.Term).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Compares the vocabulary of every analysis of <paramref name="pipelineVersion"/> with the current one and queues the
    /// plausibly affected files. Idempotent (call before every run and when showing counts); cheap when nothing changed.
    /// Holds everything back while terms of the vocabulary last applied are missing from the file
    /// (<see cref="VocabularyChangeSummary.Missing"/>): nothing is dropped, queued or recorded, and runs do
    /// not start. <paramref name="accept"/>: the missing terms the user agreed to remove ("Accept" on the overview).
    /// </summary>
    public static VocabularyChangeSummary Apply(Catalog catalog, Vocabulary vocab, string pipelineVersion, DateTimeOffset now, AppLog? log = null,
        IReadOnlyCollection<string>? accept = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(vocab);
        var plan = Plan(catalog, vocab, pipelineVersion, accept);
        if (plan.Missing.Count > 0)
        {
            return new VocabularyChangeSummary([], [], [], catalog.PendingReanalysis()) { Missing = plan.Missing };
        }
        // sentences that name a name declined or switched off since they were made are made again
        SentenceNames.Apply(catalog, vocab, log);
        if (plan.Old.Count == 0)
        {
            // also when only groups changed: the stored state keeps them for "Add back"
            var snapshot = Snapshot(vocab);
            if (catalog.VocabularySnapshot(plan.Fingerprint) != snapshot || catalog.AppliedVocabulary(vocab.Language) != plan.Fingerprint)
            {
                catalog.ApplyVocabularyChange(plan.Fingerprint, snapshot, vocab.Language, [.. vocab.AllTerms], pipelineVersion, [], new Dictionary<long, string>(), now);
            }
            return new VocabularyChangeSummary([], [], [], catalog.PendingReanalysis());
        }
        var (fingerprint, old, added, removed, changed, queue) = (plan.Fingerprint, plan.Old, plan.Added, plan.Removed, plan.Changed, plan.Queue);

        // logged once per change: files waiting for their new analysis keep the old vocabulary, so every later check
        // would find the same difference again and log it at every check for days
        var waiting = catalog.QueuedForReanalysis();
        var newlyQueued = queue.Keys.Count(f => !waiting.Contains(f));
        var moved = plan.OldFiles.Count(f => !queue.ContainsKey(f) && !waiting.Contains(f));
        catalog.ApplyVocabularyChange(fingerprint, Snapshot(vocab), vocab.Language, [.. vocab.AllTerms], pipelineVersion, old, queue, now);
        var summary = new VocabularyChangeSummary([.. added], [.. removed], [.. changed], catalog.PendingReanalysis());
        if (log is not null && newlyQueued + moved > 0 && (added.Count + removed.Count + changed.Count > 0 || queue.Count > 0))
        {
            static string List(IReadOnlyCollection<string> s) => s.Count == 0 ? "-" : string.Join(", ", s.Take(20)) + (s.Count > 20 ? $" … (+{s.Count - 20})" : "");
            log.Info("Vocabulary", $"Vocabulary changed - new: {List(added)}; removed: {List(removed)}; rule changed: {List(changed)} " +
                $"-> {queue.Count} files to analyse again, {summary.Queued} open in total");
        }
        return summary;
    }

    /// <summary>
    /// How many files <see cref="Apply"/> would newly queue for <paramref name="vocab"/> (not counting those already
    /// waiting) - read only, nothing is recorded. 0 while terms are missing (the change would be held back).
    /// </summary>
    public static int Preview(Catalog catalog, Vocabulary vocab, string pipelineVersion)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(vocab);
        var plan = Plan(catalog, vocab, pipelineVersion, null);
        if (plan.Missing.Count > 0 || plan.Queue.Count == 0)
        {
            return 0;
        }
        var waiting = catalog.QueuedForReanalysis();
        return plan.Queue.Keys.Count(f => !waiting.Contains(f));
    }

    /// <summary>What a change of the vocabulary means for the analyses of a pipeline version, computed without writing anything.</summary>
    private sealed record Planned(string Fingerprint, IReadOnlyList<string> Missing, IReadOnlyList<string> Old, IReadOnlyList<long> OldFiles,
        SortedSet<string> Added, SortedSet<string> Removed, SortedSet<string> Changed, Dictionary<long, string> Queue);

    private static Planned Plan(Catalog catalog, Vocabulary vocab, string pipelineVersion, IReadOnlyCollection<string>? accept)
    {
        var fingerprint = Fingerprint(vocab);
        var added = new SortedSet<string>(StringComparer.Ordinal);
        var removed = new SortedSet<string>(StringComparer.Ordinal);
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        var queue = new Dictionary<long, string>();
        var missing = MissingTerms(catalog, vocab, fingerprint, accept);
        if (missing.Count > 0)
        {
            return new(fingerprint, missing, [], [], added, removed, changed, queue);
        }
        var current = Entries(vocab).ToDictionary(e => e.Term, StringComparer.Ordinal);
        var groups = catalog.AnalysesByVocabulary(pipelineVersion);
        var old = groups.Keys.Where(k => k != fingerprint).ToList();
        if (old.Count == 0)
        {
            return new(fingerprint, [], [], [], added, removed, changed, queue);
        }

        List<(long File, string Tag, string Kind)>? candidates = null;
        List<(long File, string Name, CandidateKind Kind)>? unknown = null;
        Dictionary<long, string>? sentences = null;
        IReadOnlyDictionary<long, IReadOnlySet<string>>? ownTags = null;
        var greetingsGroup = vocab.GreetingsGroup;
        var german = vocab.Language == Vocabulary.German;
        foreach (var key in old)
        {
            var files = groups[key];
            var snap = key.Length > 0 ? catalog.VocabularySnapshot(key) : null;
            if (snap is null)
            {
                // Analysed before the fingerprint existed ("v5") or with an unknown vocabulary: the same version number
                // means the same vocabulary; anything else cannot be compared -> every such file (the former behaviour).
                if (key != $"v{vocab.Version}")
                {
                    foreach (var f in files)
                    {
                        queue.TryAdd(f.File, "vocabulary state unknown");
                    }
                }
                continue;
            }
            var before = Parse(snap);
            candidates ??= catalog.AllCandidates();
            unknown ??= catalog.AllUnknownNames();
            var inGroup = files.Select(f => f.File).ToHashSet();
            void Queue(IEnumerable<long> hits, string reason)
            {
                foreach (var f in hits.Where(inGroup.Contains))
                {
                    queue.TryAdd(f, reason);
                }
            }
            IEnumerable<long> WithCandidate(Func<(long File, string Tag, string Kind), bool> match) => candidates.Where(match).Select(c => c.File);

            removed.UnionWith(before.Values.Where(b => IsTerm(b) && !current.ContainsKey(b.Term)).Select(b => b.Term));
            foreach (var off in before.Values.Where(b => b.Kind == "off" && !current.ContainsKey(b.Term)))
            {
                changed.Add(off.Term);
                if (AreaTypes(off.Term, vocab) is { } types)
                {
                    Queue(files.Where(f => f.ImageType is not null && types.Contains(f.ImageType)).Select(f => f.File), $"on again: {off.Term}");
                }
            }
            foreach (var (term, e) in current)
            {
                if (e.Kind == "off")
                {
                    continue; // switched off: its terms are gone from the list (dropped like removed terms)
                }
                if (e.Kind == "alias")
                {
                    if (!before.TryGetValue(term, out var wasAlias) || wasAlias != e)
                    {
                        // another word for a greeting: files whose text contains it; a name approved under another
                        // spelling (or mapped to an existing name): files where a model used that spelling
                        Queue(vocab.Greetings.Contains(e.Group)
                            ? files.Where(f => f.Text is not null && TagPipeline.HasWords(f.Text, term)).Select(f => f.File)
                            : unknown.Where(u => string.Equals(u.Name, term, StringComparison.OrdinalIgnoreCase)).Select(u => u.File),
                            $"spelling {term} = {e.Group}");
                    }
                    continue;
                }
                if (!before.TryGetValue(term, out var was))
                {
                    added.Add(term);
                    var reason = $"new term {term}";
                    Queue(WithCandidate(c => c.Tag == term), reason);
                    switch (e.Kind)
                    {
                        case "type":
                            Queue(files.Select(f => f.File), reason);
                            break;
                        case "content" when e.Group == greetingsGroup:
                            // a greeting: files with a proposal of another greeting, and files whose text contains it
                            var greetings = before.Values.Where(b => b.Kind == "content" && b.Group == e.Group).Select(b => b.Term).ToHashSet(StringComparer.Ordinal);
                            Queue(WithCandidate(c => greetings.Contains(c.Tag)), reason);
                            Queue(files.Where(f => f.Text is not null && TagPipeline.HasWords(f.Text, term)).Select(f => f.File), reason);
                            break;
                        case "content":
                            // files with a description (the models' or the user's own, also an outdated one): those it
                            // names; files without one: those where a model proposed a term of the same group. Own tags
                            // of the user that name it count either way.
                            if (sentences is null)
                            {
                                var all = groups.Values.SelectMany(g => g.Select(f => f.File)).ToList();
                                sentences = catalog.Descriptions(all).Where(d => d.Value.Text.Length > 0).ToDictionary(d => d.Key, d => d.Value.Text);
                                foreach (var (f, text) in catalog.OwnDescriptions(all))
                                {
                                    sentences[f] = sentences.TryGetValue(f, out var theirs) ? theirs + "\n" + text : text;
                                }
                                ownTags = catalog.MissingTags(all);
                            }
                            var related = (vocab.Categories.GetValueOrDefault(e.Group) ?? []).ToHashSet(StringComparer.Ordinal);
                            Queue(candidates.Where(c => related.Contains(c.Tag) && !sentences.ContainsKey(c.File)).Select(c => c.File), reason);
                            Queue(sentences.Where(s => TermGaps.Mentions(s.Value, term, german)).Select(s => s.Key), reason);
                            Queue(ownTags!.Where(o => o.Value.Any(t => TermGaps.Mentions(t, term, german))).Select(o => o.Key), reason);
                            break;
                        case "topic":
                            var memes = files.Where(f => f.ImageType is not null && vocab.TopicTypes.Contains(f.ImageType)).Select(f => f.File).ToHashSet();
                            Queue(WithCandidate(c => c.Kind == "topic").Where(memes.Contains), reason);
                            Queue(files.Where(f => memes.Contains(f.File) && f.Text is not null && TagPipeline.HasTopicWord(f.Text, term)).Select(f => f.File), reason);
                            break;
                        default: // franchise, celebrity, template: where a model already named it (or one of its aliases)
                            var names = vocab.Aliases.Where(a => a.Value == term).Select(a => a.Key).Append(term).ToHashSet(StringComparer.OrdinalIgnoreCase);
                            Queue(unknown.Where(u => names.Contains(u.Name)).Select(u => u.File), reason);
                            break;
                    }
                }
                else if (Compared(was, greetingsGroup) != Compared(e, greetingsGroup))
                {
                    changed.Add(term);
                    if (e.Kind == "type" && e.Group == NoTag)
                    {
                        continue; // no longer a tag: dropped at once (not in AllTerms), nothing to analyse
                    }
                    Queue(WithCandidate(c => c.Tag == term), $"rule changed: {term}");
                    if (e.Kind == "content" && e.Group == greetingsGroup && was.Group != e.Group)
                    {
                        Queue(files.Where(f => f.Text is not null && TagPipeline.HasWords(f.Text, term)).Select(f => f.File), $"rule changed: {term}");
                    }
                }
            }
        }
        return new(fingerprint, [], old, [.. old.SelectMany(k => groups[k].Select(f => f.File))], added, removed, changed, queue);
    }

    /// <summary>The terms of the vocabulary last applied that are missing from <paramref name="vocab"/> (read only).</summary>
    public static IReadOnlyList<string> Missing(Catalog catalog, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(vocab);
        return MissingTerms(catalog, vocab, Fingerprint(vocab), null);
    }

    /// <summary>
    /// "Add back": writes <paramref name="terms"/> back into the vocabulary file from the stored state of
    /// the vocabulary last applied for its tag language. Returns the terms it could not add back: image types (their fixed
    /// key is not stored), words the file now uses otherwise (an alias, another letter case, a declined name) and words
    /// not in that state.
    /// </summary>
    public static IReadOnlyList<string> Restore(Catalog catalog, string vocabularyPath, IReadOnlyCollection<string> terms)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(terms);
        var file = Vocabulary.LoadFile(vocabularyPath);
        if (catalog.AppliedVocabulary(file.Language) is not { } applied || catalog.VocabularySnapshot(applied) is not { } snapshot)
        {
            return [.. terms];
        }
        var entries = Parse(snapshot);
        var restore = new List<VocabularyFile.Restored>();
        var left = new List<string>();
        foreach (var t in terms.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (file.DefinedTerms.Contains(t))
            {
                continue; // back already
            }
            if (!entries.TryGetValue(t, out var e) || !IsTerm(e) || e.Kind == "type" || file.Canonical(t) is not null
                || file.DeclinedNames.Contains(t, StringComparer.OrdinalIgnoreCase))
            {
                left.Add(t);
                continue;
            }
            restore.Add(new(t, e.Kind, e.Group, e.Sensitive));
        }
        if (restore.Count > 0)
        {
            VocabularyFile.Restore(vocabularyPath, restore);
        }
        return left;
    }

    /// <summary>Normalises a name from outside (e.g. the imgflip list) to a valid tag, or null: apostrophes dropped, other signs become spaces.</summary>
    public static string? ToTag(string name)
    {
        var s = name.Normalize(NormalizationForm.FormC).Replace("'", "", StringComparison.Ordinal).Replace("’", "", StringComparison.Ordinal);
        s = NotAllowed().Replace(s, " ");
        s = Spaces().Replace(s, " ").Trim(' ', '-');
        return s.Length > 0 && Vocabulary.IsValidTag(s) ? s : null;
    }

    [GeneratedRegex(@"[^\p{L}\p{N} \-]")]
    private static partial Regex NotAllowed();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex Spaces();
}

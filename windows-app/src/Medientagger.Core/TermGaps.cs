using System.Globalization;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>A description and whether its file has no tag (<see cref="ReviewScope.WithoutTags"/>).</summary>
public sealed record GapSentence(string Text, bool WithoutTags);

/// <summary>
/// A word that is no term, in how many files' descriptions it stands and how many of them have no tag; with
/// <paramref name="Own"/> an own tag of the user on <paramref name="Files"/> files instead.
/// </summary>
public sealed record TermGap(string Word, int Files, int WithoutTags, bool Own = false);

/// <summary>
/// Missing terms for the term list page: words that often stand in the descriptions of photos and videos but are no
/// term of the term list. Counted locally from the stored sentences, without a model. German takes the nouns (capital
/// letter), English every word without fillers; singular and plural count as one word, shown in the shorter form.
/// Left out: terms (<see cref="Vocabulary.DefinedTerms"/>, which keeps blocked terms and the names of switched-off areas)
/// and other words for them, compounds that end in a term ("Holztisch"), declined names, words the user does not want
/// suggested (<see cref="Vocabulary.NotSuggested"/>) and general words.
/// The sentences of memes are never used: they may name people (<see cref="Sentences"/>). <see cref="For"/> puts the
/// user's own tags that are no term before them (<see cref="Own"/>).
/// </summary>
public static partial class TermGaps
{
    /// <summary>A word must stand in at least this many files' descriptions.</summary>
    public const int MinFiles = 3;

    /// <summary>At most this many words, the most files without a tag first.</summary>
    public const int Max = 20;

    // shorter parts of a compound are often general ("Holzboden"): only terms of at least this length count as its end
    private const int MinCompoundEnd = 4;

    // general words per tag language (Words/general.<language>.txt, built into this DLL)
    private const string WordsPrefix = "Medientagger.Words.general.";

    private static readonly Lazy<Dictionary<string, HashSet<string>>> General = new(LoadGeneral);

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}-]*")]
    private static partial Regex WordPattern();

    /// <summary>
    /// Every suggestion for the term list from <paramref name="files"/>: first the user's own tags that are no term
    /// (<see cref="Own"/>), then the words of the descriptions (<see cref="Find"/>, only with a description version);
    /// each word once, at most <see cref="Max"/>.
    /// </summary>
    public static IReadOnlyList<TermGap> For(Catalog catalog, IReadOnlyList<CatalogFile> files, SentenceVersion? version, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(vocab);
        var german = vocab.Language == Vocabulary.German;
        var own = Own(catalog.MissingTags(files.Select(f => f.Id)), vocab);
        var described = version is { } v ? Find(Sentences(catalog, files, v, vocab), vocab) : [];
        var ownStems = own.Select(g => Stem(g.Word, german)).ToHashSet(StringComparer.Ordinal);
        return [.. own.Concat(described.Where(g => !ownStems.Contains(Stem(g.Word, german)))).Take(Max)];
    }

    /// <summary>
    /// The user's own tags (entered at "Missing a tag?" or on the files page, <paramref name="tags"/> per file) that are no
    /// term - from one file on, since the user wrote them; left out like <see cref="Find"/> leaves words out, except that a
    /// compound ending in a term stays (the user chose it). Singular and plural count as one; most files first.
    /// </summary>
    public static IReadOnlyList<TermGap> Own(IReadOnlyDictionary<long, IReadOnlySet<string>> tags, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(vocab);
        var german = vocab.Language == Vocabulary.German;
        var known = KnownStems(vocab, german);
        var groups = new Dictionary<string, (Dictionary<string, int> Forms, HashSet<long> Files)>(StringComparer.Ordinal);
        // the same test as Suggested, with the known words read once
        foreach (var (file, own) in tags)
        {
            foreach (var tag in own)
            {
                var stem = Stem(tag, german);
                if (known.Contains(stem))
                {
                    continue;
                }
                if (!groups.TryGetValue(stem, out var g))
                {
                    groups[stem] = g = (new Dictionary<string, int>(StringComparer.Ordinal), []);
                }
                g.Forms[tag] = g.Forms.GetValueOrDefault(tag) + 1;
                g.Files.Add(file);
            }
        }
        return [.. groups.Values
            .Select(g => new TermGap(
                g.Forms.OrderBy(f => f.Key.Length).ThenByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).First().Key,
                g.Files.Count, 0, Own: true))
            .OrderByDescending(g => g.Files).ThenBy(g => g.Word, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Whether <paramref name="tag"/>, entered as an own tag, is among the suggestions of <see cref="Own"/>: not a term or
    /// another word for one, not a declined name, a word not wanted or a general word.
    /// </summary>
    public static bool Suggested(string tag, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(vocab);
        var german = vocab.Language == Vocabulary.German;
        return !KnownStems(vocab, german).Contains(Stem(tag, german));
    }

    /// <summary>The missing terms in <paramref name="sentences"/> under <paramref name="vocab"/> (see the class).</summary>
    public static IReadOnlyList<TermGap> Find(IEnumerable<GapSentence> sentences, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(sentences);
        ArgumentNullException.ThrowIfNull(vocab);
        var german = vocab.Language == Vocabulary.German;
        var known = KnownStems(vocab, german);
        var compoundEnds = german ? known.Where(k => k.Length >= MinCompoundEnd).ToList() : [];
        var groups = new Dictionary<string, (Dictionary<string, int> Forms, HashSet<int> Files, HashSet<int> WithoutTags)>(StringComparer.Ordinal);
        var index = 0;
        foreach (var s in sentences)
        {
            foreach (var word in Words(s.Text, german))
            {
                var stem = Stem(word, german);
                if (known.Contains(stem) || compoundEnds.Exists(k => stem.Length > k.Length && stem.EndsWith(k, StringComparison.Ordinal)))
                {
                    continue;
                }
                if (!groups.TryGetValue(stem, out var g))
                {
                    groups[stem] = g = (new Dictionary<string, int>(StringComparer.Ordinal), [], []);
                }
                g.Forms[word] = g.Forms.GetValueOrDefault(word) + 1;
                g.Files.Add(index);
                if (s.WithoutTags)
                {
                    g.WithoutTags.Add(index);
                }
            }
            index++;
        }
        return [.. groups.Values
            .Where(g => g.Files.Count >= MinFiles)
            .Select(g => new TermGap(
                g.Forms.OrderBy(f => f.Key.Length).ThenByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).First().Key,
                g.Files.Count, g.WithoutTags.Count))
            .OrderByDescending(g => g.WithoutTags).ThenByDescending(g => g.Files).ThenBy(g => g.Word, StringComparer.Ordinal)
            .Take(Max)];
    }

    /// <summary>
    /// The sentences to look at: the current descriptions of the analysed ones of <paramref name="files"/>, without those
    /// of memes, each with whether its file has no tag.
    /// </summary>
    public static IReadOnlyList<GapSentence> Sentences(Catalog catalog, IReadOnlyList<CatalogFile> files, SentenceVersion version, Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(vocab);
        var items = ReviewScope.Items(catalog, files).Where(i => vocab.MemeType.Length == 0 || i.Result.ImageType != vocab.MemeType).ToList();
        var without = ReviewScope.WithoutTags(items).Select(i => i.File.Id).ToHashSet();
        var sentences = catalog.CurrentDescriptions(items.Select(i => i.File.Id), version);
        return [.. items.Where(i => sentences.TryGetValue(i.File.Id, out var t) && t.Length > 0)
            .Select(i => new GapSentence(sentences[i.File.Id], without.Contains(i.File.Id)))];
    }

    /// <summary>
    /// Whether <paramref name="text"/> (a description or an own tag) names <paramref name="term"/>: as whole words, or -
    /// a term of one word - as a word of the text in its singular or plural, in German also at the end of a compound
    /// ("Holztisch" names "Tisch"; only terms of at least <see cref="MinCompoundEnd"/> letters). A new term analyses the
    /// files again whose description names it.
    /// </summary>
    internal static bool Mentions(string text, string term, bool german)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(term);
        if (TagPipeline.HasWords(text, term))
        {
            return true;
        }
        if (term.Contains(' ', StringComparison.Ordinal))
        {
            return false;
        }
        var stem = Stem(term, german);
        return Words(text, german).Select(w => Stem(w, german))
            .Any(s => s == stem || german && stem.Length >= MinCompoundEnd && s.EndsWith(stem, StringComparison.Ordinal));
    }

    /// <summary>German: the words with a capital letter (nouns); English: every word in lower case. Each word once.</summary>
    private static IEnumerable<string> Words(string text, bool german) =>
        WordPattern().Matches(text).Select(m => m.Value)
            .Where(w => w.Length >= 3 && (!german || char.IsUpper(w[0])))
            .Select(w => german ? w : w.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal);

    private static HashSet<string> KnownStems(Vocabulary vocab, bool german) =>
        vocab.DefinedTerms.Concat(vocab.ImageTypes).Concat(vocab.Aliases.Keys).Concat(vocab.DeclinedNames).Concat(vocab.NotSuggested)
            .Concat(General.Value.GetValueOrDefault(vocab.Language) ?? [])
            .Select(w => Stem(w, german)).ToHashSet(StringComparer.Ordinal);

    private static Dictionary<string, HashSet<string>> LoadGeneral()
    {
        var asm = typeof(TermGaps).Assembly;
        var all = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(WordsPrefix, StringComparison.Ordinal) && n.EndsWith(".txt", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream(name)!, System.Text.Encoding.UTF8);
            all[name[WordsPrefix.Length..^".txt".Length]] = new HashSet<string>(
                reader.ReadToEnd().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')), StringComparer.Ordinal);
        }
        return all;
    }

    /// <summary>Lower case without diacritics and one plural or case ending, so "Männer" and "Mann" meet.</summary>
    private static string Stem(string word, bool german)
    {
        // decomposed, the umlaut is a mark after its base letter
        var w = new string([.. word.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);
        string[] endings = german ? ["ern", "en", "er", "es", "e", "n", "s"] : ["s"];
        foreach (var end in endings)
        {
            // a doubled last letter belongs to the word ("Mann", "Fass"), it is no ending
            if (w.Length - end.Length >= 3 && w.EndsWith(end, StringComparison.Ordinal) && !(end.Length == 1 && w.EndsWith(end + end, StringComparison.Ordinal)))
            {
                return w[..^end.Length];
            }
        }
        return w;
    }
}

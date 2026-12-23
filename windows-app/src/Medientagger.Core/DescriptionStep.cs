using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>
/// The version a file's sentence must have to count as current: <see cref="Base"/> (logic, tag language, models) for
/// every variant, followed by <see cref="MemeSuffix"/> for the meme sentence - the switched-off areas its question leaves
/// out, so that switching one describes only the memes again. The release of the sentences belongs to <see cref="Base"/>.
/// </summary>
public sealed record SentenceVersion(string Base, string MemeSuffix = "")
{
    public static implicit operator SentenceVersion(string version) => FromString(version);

    public static SentenceVersion FromString(string version) => new(version);

    /// <summary>The version a sentence of <paramref name="variant"/> is stored with.</summary>
    public string For(DescriptionVariant variant) => variant == DescriptionVariant.Meme ? Base + MemeSuffix : Base;

    public override string ToString() => Base + MemeSuffix;
}

/// <summary>A sentence and how it came about.</summary>
/// <param name="Text">The sentence; "" for none.</param>
/// <param name="Questions">How often the model was asked (2: the first answer named a name that is not allowed).</param>
/// <param name="LeftOut">The second answer named one too: the file gets no sentence.</param>
public sealed record DescriptionAnswer(string Text, int Questions, bool LeftOut);

/// <summary>
/// Names a sentence must not contain: the names the user declined, and while their area is switched off the
/// franchises, celebrities and meme templates of the vocabulary with the aliases that lead to them. Found as whole words,
/// letter case ignored, also with a genitive ending ("Merkels", "Scholz'").
/// </summary>
public static class SentenceNames
{
    /// <summary>The names not allowed in a sentence under <paramref name="vocab"/>, longest first.</summary>
    public static IReadOnlyList<string> NotAllowed(Vocabulary vocab)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        var off = vocab.SwitchedOffNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. vocab.DeclinedNames.Concat(off).Concat(vocab.Aliases.Where(a => off.Contains(a.Value)).Select(a => a.Key))
            .Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length)];
    }

    /// <summary>A pattern that finds any of <paramref name="names"/>; null for none.</summary>
    public static Regex? Pattern(IReadOnlyList<string> names) => names.Count == 0 ? null : new Regex(
        $@"(?<![\p{{L}}\p{{N}}])(?<name>{string.Join("|", names.Select(Words))})(?:s|'s|’s|'|’)?(?![\p{{L}}\p{{N}}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Marks every stored sentence that names a name not allowed under <paramref name="vocab"/> - declined or switched
    /// off after the sentence was made - to be made again by the next run (<see cref="Catalog.DescribeAgain"/>); its
    /// upload then replaces the sentence on the server. Cheap when no name is ruled out. Returns how many.
    /// </summary>
    public static int Apply(Catalog catalog, Vocabulary vocab, AppLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (Pattern(NotAllowed(vocab)) is not { } pattern)
        {
            return 0;
        }
        var named = catalog.SentencesToCheck().Where(s => pattern.IsMatch(s.Text)).Select(s => s.File).ToList();
        if (named.Count > 0)
        {
            catalog.DescribeAgain(named);
            // never the sentences or the names: the log goes into problem reports
            log?.Info("Vocabulary", $"{named.Count} descriptions name a name that is not allowed - they are made again in the next run");
        }
        return named.Count;
    }

    /// <summary>The names <paramref name="pattern"/> finds in <paramref name="text"/>, as written there, each once.</summary>
    public static IReadOnlyList<string> Find(Regex? pattern, string text) => pattern is null || text.Length == 0 ? [] :
        [.. pattern.Matches(text).Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase)];

    // the words of a name with any white space between them
    private static string Words(string name) => string.Join(@"\s+", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));
}

/// <summary>Which description a file gets.</summary>
public enum DescriptionVariant
{
    /// <summary>No description (an own video).</summary>
    None,

    /// <summary>What the image shows, without names.</summary>
    Plain,

    /// <summary>What a meme is about: may name well-known people and characters and the topic of the joke.</summary>
    Meme,
}

/// <summary>The model as the description step sees it (Ollama in the app, a fake in tests).</summary>
public interface IDescriber
{
    /// <summary>The proposing model, asked once with all frames of the file, constrained by a JSON schema.</summary>
    Task<JsonDocument> DescribeAsync(IReadOnlyList<byte[]> frames, string prompt, JsonObject schema, CancellationToken ct);
}

/// <summary>
/// One sentence per file about what the image shows, searchable in Nextcloud next to the tags. A step of its own after
/// the tag analysis, with its own <see cref="Version"/>: it needs only the image type the tags found, never changes a
/// tag, and a new version (other questions) describes the files again without analysing their tags. Images get the
/// plain sentence, memes (also video memes) the meme sentence, other videos none. No second model checks the sentence;
/// the user's review of the sample measures it (its own error rate). A switched-off area is not asked for in the meme
/// question, and an answer that names a name that is not allowed (<see cref="SentenceNames"/>) is asked once more with
/// that name ruled out; if the second answer names one too, the file gets no sentence.
/// </summary>
public sealed class DescriptionStep(Vocabulary vocab, ModelIdentity? models = null)
{
    /// <summary>Version of the questions and rules; a change describes every file again (the tags stay).</summary>
    public const string LogicVersion = "d1";

    /// <summary>Longest stored sentence (characters); the model is asked for at most 15 or 20 words.</summary>
    public const int MaxLength = 200;

    private DescriptionPrompts Prompts { get; } = ModelPrompts.For(vocab.Language).Description;

    private string MemeQuestion { get; } = MemeQuestionFor(ModelPrompts.For(vocab.Language).Description, vocab.DisabledAreas);

    private Regex? NotAllowed { get; } = SentenceNames.Pattern(SentenceNames.NotAllowed(vocab));

    /// <summary>
    /// Logic version, tag language and models ("d1", "d1-en", "d1-m1a2b3c4d"): the sentence is written in the tag
    /// language by the proposing model; the meme sentence adds the switched-off areas its question leaves out.
    /// </summary>
    public SentenceVersion Version { get; } = VersionFor(vocab.Language, models, vocab.DisabledAreas);

    /// <summary>The <see cref="Version"/> for this tag language, these models and switched-off areas (without loading a vocabulary).</summary>
    public static SentenceVersion VersionFor(string tagLanguage, ModelIdentity? models = null, IEnumerable<AnalysisArea>? disabledAreas = null)
    {
        var off = disabledAreas?.ToHashSet() ?? [];
        // "-o" and a letter per area whose names the meme question leaves out
        var letters = string.Concat(new[] { (AnalysisArea.Celebrities, 'c'), (AnalysisArea.Franchises, 'f'), (AnalysisArea.Templates, 't') }
            .Where(a => off.Contains(a.Item1)).Select(a => a.Item2));
        return new(LogicVersion + ModelPrompts.For(tagLanguage).VersionSuffix + (models ?? ModelIdentity.From(OllamaSettings.Default, null)).VersionSuffix,
            letters.Length == 0 ? "" : "-o" + letters);
    }

    // the meme question without the switched-off areas; with all of them on the measured question word for word
    private static string MemeQuestionFor(DescriptionPrompts p, IReadOnlySet<AnalysisArea> off)
    {
        var l = p.Limits;
        var people = !off.Contains(AnalysisArea.Celebrities);
        var characters = !off.Contains(AnalysisArea.Franchises);
        var names = people && characters ? l.MemeNames : people ? l.MemeNamesWithoutCharacters : characters ? l.MemeNamesWithoutPeople : l.MemeNamesNone;
        var question = p.Meme.Replace(l.MemeNames, names, StringComparison.Ordinal);
        if (!characters)
        {
            question += " " + l.NoFranchises;
        }
        if (off.Contains(AnalysisArea.Templates))
        {
            question += " " + l.NoTemplates;
        }
        return question;
    }

    /// <summary>The variant for a file of this image type (as the tag analysis found it; null = unknown).</summary>
    public DescriptionVariant VariantFor(string? imageType, bool video) =>
        imageType is not null && vocab.MemeType.Length > 0 && imageType == vocab.MemeType ? DescriptionVariant.Meme
        : video ? DescriptionVariant.None
        : DescriptionVariant.Plain;

    /// <summary>The question for a variant; for the frames of a video with a sentence saying so first.</summary>
    public string Prompt(DescriptionVariant variant, bool video) =>
        (video ? Prompts.VideoIntro : "") + (variant == DescriptionVariant.Meme ? MemeQuestion : Prompts.Plain);

    /// <summary>The sentence for the frames of one file; "" for <see cref="DescriptionVariant.None"/>, an empty answer or a left-out one.</summary>
    public async Task<string> DescribeAsync(IReadOnlyList<byte[]> frames, DescriptionVariant variant, bool video, IDescriber describer,
        CancellationToken ct = default) =>
        (await DescribeCheckedAsync(frames, variant, video, describer, ct).ConfigureAwait(false)).Text;

    /// <summary>
    /// The sentence for the frames of one file and how it came about: an answer that names a name that is not allowed is
    /// asked once more with the names it named ruled out; if that answer names one too, the file gets no sentence.
    /// </summary>
    public async Task<DescriptionAnswer> DescribeCheckedAsync(IReadOnlyList<byte[]> frames, DescriptionVariant variant, bool video,
        IDescriber describer, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(describer);
        if (variant == DescriptionVariant.None)
        {
            return new("", 0, false);
        }
        if (frames.Count == 0)
        {
            throw new ArgumentException("no frames", nameof(frames));
        }
        var question = Prompt(variant, video);
        var text = await AskAsync(question).ConfigureAwait(false);
        var named = SentenceNames.Find(NotAllowed, text);
        if (named.Count == 0)
        {
            return new(text, 1, false);
        }
        var again = await AskAsync(question + " " + Prompts.Limits.Avoid.Replace("{names}", string.Join(", ", named), StringComparison.Ordinal))
            .ConfigureAwait(false);
        return SentenceNames.Find(NotAllowed, again).Count == 0 ? new(again, 2, false) : new("", 2, true);

        async Task<string> AskAsync(string prompt)
        {
            using var doc = await describer.DescribeAsync(frames, prompt, Prompts.Schema(), ct).ConfigureAwait(false);
            var root = doc.RootElement;
            return Clean(root.ValueKind == JsonValueKind.Object && root.TryGetProperty(Prompts.Field, out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString() ?? "" : "");
        }
    }

    /// <summary>One line: control characters and runs of white space become single spaces, at most <see cref="MaxLength"/> characters.</summary>
    internal static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            sb.Append(c);
        }
        var clean = sb.ToString();
        if (clean.Length <= MaxLength)
        {
            return clean;
        }
        // never cut a surrogate pair in half
        var cut = char.IsHighSurrogate(clean[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
        return clean[..cut].TrimEnd();
    }
}

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>
/// The fixed keys of the image types (vocabulary file → "imageTypes": { key: name }). The code only works with these
/// keys; the names are the tags in the vocabulary's language ("photo" = "Foto" / "Photo").
/// </summary>
public static class ImageTypeKeys
{
    public const string Photo = "photo";
    public const string Meme = "meme";
    public const string Screenshot = "screenshot";
    public const string Comic = "comic";
    public const string Graphic = "graphic";
    public const string Document = "document";

    /// <summary>Types whose images may get franchises (series, films, games).</summary>
    internal static readonly IReadOnlySet<string> Franchises = new HashSet<string>(StringComparer.Ordinal) { Meme, Comic, Screenshot, Graphic };

    /// <summary>Types whose images may get celebrities - never own photos.</summary>
    internal static readonly IReadOnlySet<string> Celebrities = new HashSet<string>(StringComparer.Ordinal) { Meme, Screenshot };

    /// <summary>Types whose images may get meme topics; templates only for <see cref="Meme"/>.</summary>
    internal static readonly IReadOnlySet<string> Topics = new HashSet<string>(StringComparer.Ordinal) { Meme, Comic };
}

/// <summary>
/// The controlled vocabulary of one tag language (vocabulary.json = German, vocabulary.en.json = English; synced and
/// versioned). The AI may only output words from here. Validation mirrors the server app's TagValidator so every word
/// can actually be stored as a tag.
/// </summary>
public sealed partial record Vocabulary(
    int Version,
    IReadOnlyList<string> ImageTypes,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Categories,
    IReadOnlyList<string> Franchises,
    IReadOnlyList<string> Celebrities)
{
    public const int MaxLength = 64;

    /// <summary>
    /// Tag languages: one vocabulary of the same structure per language. German is the original
    /// (vocabulary.json, the default of a config.json without a tag language); English is the fallback for a window
    /// language without tags of its own. Further languages need no code: a built-in prompts file
    /// (<see cref="ModelPrompts"/>) plus vocabulary.&lt;language&gt;.json.
    /// </summary>
    public const string German = "de";
    public const string English = "en";

    /// <summary>The tag languages the program can analyse in (those with built-in model prompts).</summary>
    public static IReadOnlyList<string> Languages => ModelPrompts.Languages;

    /// <summary>The file of a tag language in the settings folder: vocabulary.json (German), vocabulary.&lt;language&gt;.json.</summary>
    public static string FileName(string language) => language == German ? "vocabulary.json" : $"vocabulary.{language}.json";

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The tag language of this vocabulary ("language" in the file; missing = German, the original file).</summary>
    public string Language { get; init; } = German;

    /// <summary>Image type key → name (<see cref="ImageTypeKeys"/>), in file order.</summary>
    public IReadOnlyDictionary<string, string> TypeKeys { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The name of the type "photo" ("Foto"): never a tag, never checked (the restrictive case).</summary>
    public string PhotoType => TypeKeys.GetValueOrDefault(ImageTypeKeys.Photo) ?? "";

    /// <summary>The name of the type "meme".</summary>
    public string MemeType => TypeKeys.GetValueOrDefault(ImageTypeKeys.Meme) ?? "";

    /// <summary>The key of an image type name, or null.</summary>
    public string? KeyOf(string? type) =>
        type is null ? null : TypeKeys.Where(kv => kv.Value == type).Select(kv => kv.Key).FirstOrDefault();

    /// <summary>The names of the types with one of the keys.</summary>
    private HashSet<string> TypesWith(IReadOnlySet<string> keys) =>
        TypeKeys.Where(kv => keys.Contains(kv.Key)).Select(kv => kv.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>Image types whose images may get franchises (Meme, Comic, Screenshot, Graphic).</summary>
    public IReadOnlySet<string> FranchiseTypes => TypesWith(ImageTypeKeys.Franchises);

    /// <summary>Image types whose images may get celebrities (Meme, Screenshot) - never own photos.</summary>
    public IReadOnlySet<string> CelebrityTypes => TypesWith(ImageTypeKeys.Celebrities);

    /// <summary>Image types for which meme topics are allowed (Meme, Comic); templates only for <see cref="MemeType"/>.</summary>
    public IReadOnlySet<string> TopicTypes => TypesWith(ImageTypeKeys.Topics);

    /// <summary>
    /// The category whose terms are also found in the text written in the image ("Gute Nacht"), named in the file
    /// ("greetingsGroup"), or null.
    /// </summary>
    public string? GreetingsGroup { get; init; }

    /// <summary>The terms of the greetings group (empty without one).</summary>
    public IReadOnlyList<string> Greetings =>
        GreetingsGroup is not null && Categories.TryGetValue(GreetingsGroup, out var g) ? g : [];

    /// <summary>
    /// Other words for greetings ("Good night" → "Gute Nacht": many memes are English): found in the text
    /// of an image like the greeting itself, which is then checked on the image and tagged under its own name.
    /// </summary>
    public IEnumerable<KeyValuePair<string, string>> GreetingAliases => Aliases.Where(a => Greetings.Contains(a.Value));

    public IEnumerable<string> CategoryTerms => Categories.Values.SelectMany(v => v);

    /// <summary>Content terms that need both models at the strict threshold (from "sensitive").</summary>
    public IReadOnlySet<string> SensitiveTerms { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Topics of memes/comics (only for a confirmed Meme or Comic).</summary>
    public IReadOnlyList<string> MemeTopics { get; init; } = [];

    /// <summary>Well-known meme templates (only for a confirmed Meme; sensitive).</summary>
    public IReadOnlyList<string> MemeTemplates { get; init; } = [];

    /// <summary>Sensitive: listed in "sensitive", or any franchise, celebrity or meme template.</summary>
    public bool IsSensitive(string tag) =>
        SensitiveTerms.Contains(tag) || Franchises.Contains(tag) || Celebrities.Contains(tag) || MemeTemplates.Contains(tag);

    /// <summary>Other words for a term ("Mensch" -> "Person"): never a tag themselves, only mapped to the term.</summary>
    public IReadOnlyDictionary<string, string> Aliases { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names the user declined on the approval page: never shown there again (never a tag either).</summary>
    public IReadOnlyList<string> DeclinedNames { get; init; } = [];

    /// <summary>
    /// Words the user does not want among the missing terms of the term list page ("notSuggested", <see cref="TermGaps"/>):
    /// kept in the file so every PC with it leaves them out. Changes no analysis (not part of the fingerprint).
    /// </summary>
    public IReadOnlyList<string> NotSuggested { get; init; } = [];

    /// <summary>Terms the user blocked in the solution assistant ("blockedTerms"): defined, but never tagged.</summary>
    public IReadOnlyList<string> BlockedTerms { get; init; } = [];

    /// <summary>Areas switched off in the settings (config.json → analysis.disabledAreas), see <see cref="WithDisabled"/>.</summary>
    public IReadOnlySet<AnalysisArea> DisabledAreas { get; init; } = new HashSet<AnalysisArea>();

    /// <summary>The franchises, celebrities and meme templates of the file whose area is switched off (no longer in their lists).</summary>
    public IReadOnlyList<string> SwitchedOffNames { get; init; } = [];

    /// <summary>Image types that are still recognised (they gate names and topics) but never become a tag.</summary>
    public IReadOnlySet<string> UntaggedTypes { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Every term defined in the file, blocked or switched-off ones included.</summary>
    public IReadOnlySet<string> DefinedTerms { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public int DefinedCount => DefinedTerms.Count;

    public bool IsTerm(string word) => DefinedTerms.Contains(word);

    public bool IsAreaEnabled(AnalysisArea area) => !DisabledAreas.Contains(area);

    public bool IsTypeTaggable(string type) => type != PhotoType && !UntaggedTypes.Contains(type);

    /// <summary>The area a term belongs to (what switching that area off would remove), or null for ordinary content terms.</summary>
    public AnalysisArea? AreaOf(string term) =>
        Celebrities.Contains(term) ? AnalysisArea.Celebrities
        : Franchises.Contains(term) ? AnalysisArea.Franchises
        : MemeTemplates.Contains(term) ? AnalysisArea.Templates
        : MemeTopics.Contains(term) ? AnalysisArea.Topics
        : Greetings.Contains(term) ? AnalysisArea.Greetings
        : ImageTypes.Contains(term) ? AnalysisArea.ImageTypeTags
        : null;

    /// <summary>Every word that can be a tag (image types except the photo type, categories, names, topics, templates).</summary>
    public IEnumerable<string> AllTerms =>
        ImageTypes.Where(IsTypeTaggable).Concat(CategoryTerms).Concat(Franchises).Concat(Celebrities).Concat(MemeTopics).Concat(MemeTemplates);

    /// <summary>The vocabulary term a word stands for (any letter case, or via an alias), or null.</summary>
    public string? Resolve(string word) =>
        AllTerms.FirstOrDefault(t => string.Equals(t, word, StringComparison.OrdinalIgnoreCase))
        ?? (Aliases.TryGetValue(word, out var target) && AllTerms.Contains(target, StringComparer.Ordinal) ? target : null);

    /// <summary>
    /// The effective vocabulary without the given areas (solution assistant / settings): their
    /// terms are never proposed or tagged and their unknown names are not collected. Image types stay recognised.
    /// </summary>
    public Vocabulary WithDisabled(IEnumerable<AnalysisArea> areas)
    {
        var off = areas.ToHashSet();
        if (off.Count == 0)
        {
            return this;
        }
        return this with
        {
            DisabledAreas = off,
            SwitchedOffNames = [.. (off.Contains(AnalysisArea.Franchises) ? Franchises : [])
                .Concat(off.Contains(AnalysisArea.Celebrities) ? Celebrities : [])
                .Concat(off.Contains(AnalysisArea.Templates) ? MemeTemplates : [])],
            Franchises = off.Contains(AnalysisArea.Franchises) ? [] : Franchises,
            Celebrities = off.Contains(AnalysisArea.Celebrities) ? [] : Celebrities,
            MemeTemplates = off.Contains(AnalysisArea.Templates) ? [] : MemeTemplates,
            MemeTopics = off.Contains(AnalysisArea.Topics) ? [] : MemeTopics,
            Categories = off.Contains(AnalysisArea.Greetings) && GreetingsGroup is not null
                ? Categories.Where(c => c.Key != GreetingsGroup).ToDictionary() : Categories,
            UntaggedTypes = off.Contains(AnalysisArea.ImageTypeTags) ? ImageTypes.ToHashSet(StringComparer.Ordinal) : UntaggedTypes,
        };
    }

    /// <summary>The file's lists minus the blocked terms (they stay defined: <see cref="DefinedTerms"/>).</summary>
    private Vocabulary WithoutBlocked()
    {
        var blocked = BlockedTerms.ToHashSet(StringComparer.Ordinal);
        if (blocked.Count == 0)
        {
            return this;
        }
        List<string> Keep(IEnumerable<string> list) => [.. list.Where(t => !blocked.Contains(t))];
        return this with
        {
            Categories = Categories.ToDictionary(c => c.Key, c => (IReadOnlyList<string>)Keep(c.Value), StringComparer.Ordinal),
            Franchises = Keep(Franchises),
            Celebrities = Keep(Celebrities),
            MemeTopics = Keep(MemeTopics),
            MemeTemplates = Keep(MemeTemplates),
            SensitiveTerms = SensitiveTerms.Where(t => !blocked.Contains(t)).ToHashSet(StringComparer.Ordinal),
            UntaggedTypes = ImageTypes.Where(blocked.Contains).ToHashSet(StringComparer.Ordinal),
        };
    }

    public int Count => ImageTypes.Count + CategoryTerms.Count() + Franchises.Count + Celebrities.Count + MemeTopics.Count + MemeTemplates.Count;

    public static string FileIn(string projectRoot, string language = German) => Path.Combine(projectRoot, FileName(language));

    /// <summary>The vocabulary in effect: the file without its blocked terms (see <see cref="WithDisabled"/> for the areas).</summary>
    public static Vocabulary Load(string path) => LoadFile(path).WithoutBlocked();

    /// <summary>The vocabulary in effect from the text of a file (a change that is not written yet, see <see cref="VocabularyFile.WithAdded"/>).</summary>
    internal static Vocabulary FromText(string json) => Parse(json).WithoutBlocked();

    /// <summary>The file as written (blocked terms still in their lists) - for changing the file (<see cref="VocabularyFile"/>).</summary>
    internal static Vocabulary LoadFile(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (ConfigException e)
        {
            throw new ConfigException($"{Path.GetFileName(path)}: {e.Message}");
        }
    }

    private static Vocabulary Parse(string json)
    {
        using var doc = JsonDocument.Parse(json, JsonOptions);
        var root = doc.RootElement;
        var version = root.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : throw Bad("version missing");
        var categories = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (!root.TryGetProperty("categories", out var cats) || cats.ValueKind != JsonValueKind.Object)
        {
            throw Bad("categories missing");
        }
        foreach (var c in cats.EnumerateObject())
        {
            categories[c.Name] = Words(c.Value, $"categories.{c.Name}");
        }
        var types = TypeMap(Get(root, "imageTypes"));
        var vocab = new Vocabulary(version, [.. types.Values], categories,
            Words(Get(root, "franchises"), "franchises"), Words(Get(root, "celebrities"), "celebrities"))
        {
            Language = root.TryGetProperty("language", out var lang) ? LanguageOf(lang) : German,
            TypeKeys = types,
            GreetingsGroup = root.TryGetProperty("greetingsGroup", out var gg)
                ? gg.ValueKind == JsonValueKind.String ? gg.GetString() : throw Bad("greetingsGroup must be a text")
                : null,
            SensitiveTerms = new HashSet<string>(
                root.TryGetProperty("sensitive", out var sens) ? Words(sens, "sensitive") : [], StringComparer.Ordinal),
            MemeTopics = root.TryGetProperty("memeTopics", out var mt) ? Words(mt, "memeTopics") : [],
            MemeTemplates = root.TryGetProperty("memeTemplates", out var mtp) ? Words(mtp, "memeTemplates") : [],
            Aliases = root.TryGetProperty("aliases", out var al) ? AliasMap(al) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            DeclinedNames = root.TryGetProperty("declinedNames", out var dn) ? Words(dn, "declinedNames") : [],
            BlockedTerms = root.TryGetProperty("blockedTerms", out var bt) ? Words(bt, "blockedTerms") : [],
            NotSuggested = root.TryGetProperty("notSuggested", out var ns) ? Words(ns, "notSuggested") : [],
        };
        vocab.Validate();
        return vocab with { DefinedTerms = vocab.AllTerms.Append(vocab.PhotoType).ToHashSet(StringComparer.Ordinal) };
    }

    private static string LanguageOf(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && Languages.Contains(e.GetString()!) ? e.GetString()!
            : throw Bad($"language must be one of: {string.Join(", ", Languages)}");

    /// <summary>"imageTypes": { "photo": "Foto", "meme": "Meme", … } - fixed keys, names in the file's language, file order kept.</summary>
    private static Dictionary<string, string> TypeMap(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw Bad("imageTypes must be an object of fixed keys and names, e.g. { \"photo\": \"Photo\", \"meme\": \"Meme\" }");
        }
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
        {
            if (!TypeKey().IsMatch(p.Name))
            {
                throw Bad($"imageTypes: key \"{p.Name}\" must consist of small letters a-z");
            }
            var name = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw Bad($"imageTypes.{p.Name}: only texts allowed");
            if (!IsValidTag(name))
            {
                throw Bad($"imageTypes.{p.Name}: \"{name}\" is not a valid tag");
            }
            if (!map.TryAdd(p.Name, name))
            {
                throw Bad($"imageTypes: key \"{p.Name}\" occurs twice");
            }
        }
        return map;
    }

    private void Validate()
    {
        if (!TypeKeys.ContainsKey(ImageTypeKeys.Photo) || !TypeKeys.ContainsKey(ImageTypeKeys.Meme))
        {
            throw Bad($"imageTypes must contain the keys \"{ImageTypeKeys.Photo}\" and \"{ImageTypeKeys.Meme}\"");
        }
        if (GreetingsGroup is not null && !Categories.ContainsKey(GreetingsGroup))
        {
            throw Bad($"greetingsGroup: \"{GreetingsGroup}\" is no category");
        }
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string word, string where)
        {
            if (!seen.TryAdd(word, where))
            {
                throw Bad($"\"{word}\" occurs twice ({seen[word]} and {where})");
            }
        }
        foreach (var t in ImageTypes)
        {
            Add(t, "imageTypes");
        }
        foreach (var (cat, words) in Categories)
        {
            foreach (var w in words)
            {
                Add(w, cat);
            }
        }
        foreach (var w in Franchises)
        {
            Add(w, "franchises");
        }
        foreach (var w in Celebrities)
        {
            Add(w, "celebrities");
        }
        foreach (var w in MemeTopics)
        {
            Add(w, "memeTopics");
        }
        foreach (var w in MemeTemplates)
        {
            Add(w, "memeTemplates");
        }
        var terms = CategoryTerms.ToHashSet(StringComparer.Ordinal);
        foreach (var w in SensitiveTerms)
        {
            if (!terms.Contains(w))
            {
                throw Bad($"sensitive: \"{w}\" is in no category");
            }
        }
        var all = AllTerms.ToHashSet(StringComparer.Ordinal);
        foreach (var (alias, target) in Aliases)
        {
            if (seen.ContainsKey(alias))
            {
                throw Bad($"aliases: \"{alias}\" is a term itself");
            }
            if (!all.Contains(target))
            {
                throw Bad($"aliases: target \"{target}\" of \"{alias}\" is not a term");
            }
        }
        foreach (var d in DeclinedNames)
        {
            if (seen.ContainsKey(d))
            {
                throw Bad($"declinedNames: \"{d}\" is a term - declined and approved at the same time is not possible");
            }
        }
        foreach (var b in BlockedTerms)
        {
            // exact spelling: a blocked word that is no term (typo, other letter case) would silently block nothing
            if (!all.Contains(b))
            {
                throw Bad($"blockedTerms: \"{b}\" is not a term (exact spelling; the photo type \"{PhotoType}\" is never a tag)");
            }
        }
    }

    /// <summary>
    /// The name is defined (any letter case; blocked and switched-off terms included), an alias, or was declined:
    /// nothing to approve.
    /// </summary>
    public bool IsDecided(string name) =>
        Canonical(name) is not null || DeclinedNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The defined term a word stands for (any letter case, or via an alias) - blocked and switched-off terms included.</summary>
    public string? Canonical(string word) =>
        DefinedTerms.FirstOrDefault(t => string.Equals(t, word, StringComparison.OrdinalIgnoreCase))
        ?? (Aliases.TryGetValue(word, out var target) ? target : null);

    private static Dictionary<string, string> AliasMap(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw Bad("aliases must be an object (\"other word\": \"term\")");
        }
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in obj.EnumerateObject())
        {
            var target = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : throw Bad($"aliases.{p.Name}: only texts allowed");
            if (!IsValidTag(p.Name) || !IsValidTag(target))
            {
                throw Bad($"aliases: \"{p.Name}\" -> \"{target}\" is not a valid tag");
            }
            if (!map.TryAdd(p.Name, target))
            {
                throw Bad($"aliases: \"{p.Name}\" occurs twice");
            }
        }
        return map;
    }

    private static JsonElement Get(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) ? e : throw Bad($"{name} missing");

    private static List<string> Words(JsonElement arr, string where)
    {
        if (arr.ValueKind != JsonValueKind.Array)
        {
            throw Bad($"{where} must be a list");
        }
        var list = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            var w = item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Bad($"{where}: only texts allowed");
            if (!IsValidTag(w))
            {
                throw Bad($"{where}: \"{w}\" is not a valid tag (only letters, digits, spaces, hyphens; at most {MaxLength} characters)");
            }
            list.Add(w);
        }
        return list;
    }

    /// <summary>Same rules as the server's TagValidator (NFC, no control chars, single spaces, pattern, length).</summary>
    public static bool IsValidTag(string w) =>
        w.IsNormalized(NormalizationForm.FormC) && w.Length is > 0 and <= MaxLength && !w.Contains("  ", StringComparison.Ordinal)
        && TagPattern().IsMatch(w);

    /// <summary>A problem in the file; <see cref="LoadFile"/> puts the file name in front.</summary>
    private static ConfigException Bad(string message) => new(message);

    [GeneratedRegex(@"^[\p{L}\p{N}](?:[\p{L}\p{N} \-]*[\p{L}\p{N}])?$")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"^[a-z]+$")]
    private static partial Regex TypeKey();
}

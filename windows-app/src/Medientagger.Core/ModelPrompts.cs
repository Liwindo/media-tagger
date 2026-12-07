using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Medientagger.Core;

/// <summary>The JSON field names of the proposal answer (stage 1), named in the prompt of the same language.</summary>
public sealed record ProposalFields(string Type, string Contents, string Franchises, string OtherFranchises, string People,
    string OtherPeople, string Topics, string Template, string OtherTemplate)
{
    public IEnumerable<string> All => [Type, Contents, Franchises, OtherFranchises, People, OtherPeople, Topics, Template, OtherTemplate];
}

/// <summary>
/// Everything the models are asked, per tag language. One data file per language,
/// <c>Prompts/prompts.&lt;language&gt;.json</c>, built into the program (not editable by users): a new tag language is
/// a new file here plus <c>vocabulary.&lt;language&gt;.json</c> - no code (further languages without
/// much rewriting).
/// <para>These texts are part of the pipeline, not of the user interface: they follow the tag language (never the
/// window language). Every change of a text changes the answers of the models, so it needs a new
/// <see cref="TagPipeline.LogicVersion"/> or <c>versionSuffix</c> (the files are analysed again) and a new measurement
/// with the sample; <c>ModelPromptsTests</c> pins each language's texts by a hash for that reason. The German texts are
/// exactly those of the measured pipeline p5 (0 of 149 and 0 of 103 tags wrong).</para>
/// </summary>
public sealed class ModelPrompts
{
    private const string ResourcePrefix = "Medientagger.Prompts.prompts.";

    /// <summary>Language code ("de", "en"), as in the vocabulary file and config.json → analysis.tagLanguage.</summary>
    public required string Language { get; init; }

    /// <summary>The language's name in itself ("Deutsch", "English") for the setup page.</summary>
    public required string Name { get; init; }

    /// <summary>Part of the pipeline version ("" for German = "p5", "-en" = "p5-en"); unique per language.</summary>
    public required string VersionSuffix { get; init; }

    /// <summary>First answer tokens that mean "yes" in this language (lower case; see <see cref="YesTokens"/>).</summary>
    public required IReadOnlyList<string> Yes { get; init; }

    public required ProposalFields Fields { get; init; }

    /// <summary>Stage 1 prompt (both models).</summary>
    public required string ProposalPrompt { get; init; }

    /// <summary>Definition of each image type key (<see cref="ImageTypeKeys"/>) for its yes/no question.</summary>
    public required IReadOnlyDictionary<string, string> TypeDefinitions { get; init; }

    private string UnknownType { get; init; } = "";

    private Dictionary<CandidateKind, string> Questions { get; init; } = [];

    private string TopicTemplate { get; init; } = "";

    /// <summary>Transcription prompt (text written in the image).</summary>
    public required string TextReaderPrompt { get; init; }

    /// <summary>One-off model check in the diagnosis: free keywords + one sentence.</summary>
    public required string CheckPrompt { get; init; }

    public required string CheckTagsDescription { get; init; }

    public required string CheckSentenceDescription { get; init; }

    private static readonly Lazy<IReadOnlyDictionary<string, ModelPrompts>> All = new(LoadAll);

    /// <summary>The tag languages the program can ask the models in (one built-in prompts file each), sorted.</summary>
    public static IReadOnlyList<string> Languages => [.. All.Value.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The prompts of a tag language; unknown languages are refused.</summary>
    public static ModelPrompts For(string language) =>
        All.Value.TryGetValue(language, out var p) ? p : throw new ConfigException($"No model prompts for the tag language \"{language}\"");

    /// <summary>
    /// Every "yes" of every language: a model may answer a question in another language than asked (German questions
    /// were always counted with "Ja" and "Yes").
    /// </summary>
    public static IReadOnlySet<string> YesTokens => AllYes.Value;

    private static readonly Lazy<HashSet<string>> AllYes = new(() => All.Value.Values.SelectMany(p => p.Yes).ToHashSet(StringComparer.Ordinal));

    /// <summary>The question for one candidate; <paramref name="typeKey"/> is the key of an image type candidate.</summary>
    public string Question(string tag, CandidateKind kind, string? typeKey = null)
    {
        var template = Questions[kind];
        if (kind == CandidateKind.Type)
        {
            var definition = typeKey is not null && TypeDefinitions.TryGetValue(typeKey, out var d) ? d : UnknownType.Replace("{tag}", tag, StringComparison.Ordinal);
            return template.Replace("{definition}", definition, StringComparison.Ordinal);
        }
        return template.Replace("{tag}", tag, StringComparison.Ordinal);
    }

    /// <summary>Stage 1 asked again with the text read from a meme (at most 500 characters, line breaks as " / ").</summary>
    public string TopicPrompt(string text) =>
        TopicTemplate.Replace("{text}", (text.Length > 500 ? text[..500] : text).ReplaceLineEndings(" / "), StringComparison.Ordinal);

    /// <summary>The schema of the one-off model check (diagnosis): free keywords + one sentence.</summary>
    public JsonObject CheckSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["tags"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["minItems"] = 1,
                ["maxItems"] = 15,
                ["description"] = CheckTagsDescription,
            },
            ["description"] = new JsonObject { ["type"] = "string", ["description"] = CheckSentenceDescription },
        },
        ["required"] = new JsonArray("tags"),
    };

    private static Dictionary<string, ModelPrompts> LoadAll()
    {
        var asm = typeof(ModelPrompts).Assembly;
        var all = new Dictionary<string, ModelPrompts>(StringComparer.Ordinal);
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = asm.GetManifestResourceStream(name)!;
            var p = Parse(stream, name[ResourcePrefix.Length..^".json".Length]);
            if (all.Values.Any(o => o.VersionSuffix == p.VersionSuffix))
            {
                throw new ConfigException($"{name}: versionSuffix \"{p.VersionSuffix}\" is used by another language");
            }
            all.Add(p.Language, p);
        }
        return all;
    }

    /// <summary>Reads and checks one prompts file (also used by the tests for every built-in file).</summary>
    internal static ModelPrompts Parse(Stream json, string fileLanguage)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s
                ? s : throw Bad(fileLanguage, $"\"{name}\" missing");
        string Text(JsonElement e, string name, params string[] placeholders)
        {
            var s = S(e, name);
            if (s.Trim().Length == 0 || placeholders.Any(ph => !s.Contains(ph, StringComparison.Ordinal)))
            {
                throw Bad(fileLanguage, $"\"{name}\" must be a text containing {string.Join(", ", placeholders)}");
            }
            return s;
        }
        JsonElement O(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : throw Bad(fileLanguage, $"\"{name}\" missing");

        var language = S(r, "language");
        if (language != fileLanguage)
        {
            throw Bad(fileLanguage, $"\"language\" is \"{language}\"");
        }
        var f = O(r, "fields");
        var fields = new ProposalFields(S(f, "type"), S(f, "contents"), S(f, "franchises"), S(f, "otherFranchises"), S(f, "people"),
            S(f, "otherPeople"), S(f, "topics"), S(f, "template"), S(f, "otherTemplate"));
        if (fields.All.Distinct(StringComparer.Ordinal).Count() != 9 || fields.All.Any(n => !System.Text.RegularExpressions.Regex.IsMatch(n, "^[a-z_]+$")))
        {
            throw Bad(fileLanguage, "the 9 field names must be different and consist of a-z and _");
        }
        var defs = O(r, "typeDefinitions");
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { ImageTypeKeys.Photo, ImageTypeKeys.Meme, ImageTypeKeys.Screenshot, ImageTypeKeys.Comic, ImageTypeKeys.Graphic, ImageTypeKeys.Document })
        {
            definitions[key] = Text(defs, key);
        }
        var q = O(r, "questions");
        var questions = new Dictionary<CandidateKind, string>
        {
            [CandidateKind.Type] = Text(q, "type", "{definition}"),
            [CandidateKind.Content] = Text(q, "content", "{tag}"),
            [CandidateKind.Franchise] = Text(q, "franchise", "{tag}"),
            [CandidateKind.Celebrity] = Text(q, "celebrity", "{tag}"),
            [CandidateKind.Topic] = Text(q, "topic", "{tag}"),
            [CandidateKind.Template] = Text(q, "template", "{tag}"),
        };
        var yes = r.TryGetProperty("yesTokens", out var y) && y.ValueKind == JsonValueKind.Array
            ? y.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString()! : "").ToList() : [];
        if (yes.Count == 0 || yes.Any(t => t.Length == 0 || !string.Equals(t, t.ToLowerInvariant(), StringComparison.Ordinal)))
        {
            throw Bad(fileLanguage, "\"yesTokens\" must list the lower-case answer words for yes");
        }
        var check = O(r, "check");
        return new ModelPrompts
        {
            Language = language,
            Name = Text(r, "name"),
            VersionSuffix = S(r, "versionSuffix"),
            Yes = yes,
            Fields = fields,
            ProposalPrompt = Text(r, "proposal"),
            TypeDefinitions = definitions,
            UnknownType = Text(r, "unknownType", "{tag}"),
            Questions = questions,
            TopicTemplate = Text(r, "topicPrompt", "{text}"),
            TextReaderPrompt = Text(r, "textReader"),
            CheckPrompt = Text(check, "prompt"),
            CheckTagsDescription = Text(check, "tagsDescription"),
            CheckSentenceDescription = Text(check, "sentenceDescription"),
        };
    }

    private static ConfigException Bad(string language, string message) => new($"prompts.{language}.json: {message}");

    /// <summary>The built-in prompts files (tests).</summary>
    internal static IEnumerable<(string Language, Stream Content)> BuiltInFiles()
    {
        var asm = typeof(ModelPrompts).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            yield return (name[ResourcePrefix.Length..^".json".Length], asm.GetManifestResourceStream(name)!);
        }
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Medientagger.Core;

public enum CandidateKind
{
    Type,
    Content,
    Franchise,
    Celebrity,
    Topic,
    Template,
}

/// <summary>One proposed tag and what the checks said. <see cref="Reason"/> explains a rejection.</summary>
public sealed record Candidate(string Tag, CandidateKind Kind, double? PVerify, double? PCross, bool Accepted, string? Reason);

public sealed record UnknownName(string Name, CandidateKind Kind);

public sealed record AnalysisResult(string? ImageType, double? ImageTypeP, IReadOnlyList<Candidate> Candidates, IReadOnlyList<UnknownName> UnknownNames, int Frames)
{
    /// <summary>Text read from the images (local vision model), or null.</summary>
    public string? Text { get; init; }

    public IReadOnlyList<string> Tags => [.. Candidates.Where(c => c.Accepted).Select(c => c.Tag)];
}

/// <summary>Reads the text written in an image (every file; see <see cref="VisionTextReader"/>).</summary>
public interface ITextReader
{
    Task<string?> ReadAsync(IReadOnlyList<byte[]> frames, CancellationToken ct);
}

/// <summary>The two models as seen by the pipeline (Ollama in the app, a fake in tests).</summary>
public interface IVisionBackend
{
    /// <summary>Stage 1 model, constrained by a JSON schema.</summary>
    Task<JsonDocument> ProposeAsync(byte[] jpeg, string prompt, JsonObject schema, CancellationToken ct);

    /// <summary>
    /// The stage 2 model asked the same proposal question (second proposer: finds what stage 1 overlooks - measured:
    /// 56 instead of 46 of 78 correct tags, 8 instead of 0 of 27 tags the user had entered as missing).
    /// Its proposals are verified exactly like those of stage 1.
    /// </summary>
    Task<JsonDocument> ProposeSecondAsync(byte[] jpeg, string prompt, JsonObject schema, CancellationToken ct);

    /// <summary>Stage 2 model: probability of "Ja".</summary>
    Task<double> VerifyAsync(byte[] jpeg, string question, CancellationToken ct);

    /// <summary>Stage 1 model asked the same yes/no question (second opinion for sensitive tags).</summary>
    Task<double> CrossCheckAsync(byte[] jpeg, string question, CancellationToken ct);

    /// <summary>
    /// Loads the models before the first file - a load can take minutes, so it has a time limit of its own instead of
    /// the one for answers. Returns what each load took. Default: nothing to load.
    /// </summary>
    Task<IReadOnlyList<ModelLoad>> PrepareAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelLoad>>([]);
}

/// <summary>
/// The built-in test image of the cross-check that tells a file's own failure from one of the system: the run puts it
/// through the same steps as the failing files (<see cref="AnalysisRunner"/>). Blue sky over a green field; always the
/// same array instance.
/// </summary>
public static class ProbeImage
{
    private static readonly Lazy<byte[]> Image = new(Create);

    public static byte[] Jpeg => Image.Value;

    private static byte[] Create()
    {
        const int w = 512, h = 384;
        var pixels = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var (b, g, r) = y < h / 2 ? ((byte)220, (byte)140, (byte)60) : ((byte)50, (byte)150, (byte)40);
            for (var x = 0; x < w; x++)
            {
                var i = ((y * w) + x) * 3;
                (pixels[i], pixels[i + 1], pixels[i + 2]) = (b, g, r);
            }
        }
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null, pixels, w * 3);
        bmp.Freeze();
        return ImagePreparer.EncodeJpeg(bmp);
    }
}

/// <summary>
/// The models of a run in Ollama. With a <see cref="ModelGate"/> every request first passes the gate, which decides
/// whether both models stay loaded or only one at a time (the text reader of <see cref="TextReader"/> too).
/// </summary>
public sealed class OllamaVisionBackend(OllamaClient client, string proposeModel, string verifyModel, ModelGate? gate = null) : IVisionBackend, IDescriber
{
    public async Task<IReadOnlyList<ModelLoad>> PrepareAsync(CancellationToken ct)
    {
        if (gate is not null)
        {
            return await gate.PrepareAsync(proposeModel, ct).ConfigureAwait(false); // the analysis starts with the proposing model
        }
        var loads = new List<ModelLoad>();
        foreach (var m in new[] { proposeModel, verifyModel }.Distinct(StringComparer.Ordinal))
        {
            loads.Add(new ModelLoad(m, await client.LoadAsync(m, ct).ConfigureAwait(false)));
        }
        return loads;
    }

    /// <summary>Reads the text in the images with the checking model.</summary>
    public VisionTextReader TextReader(string language) => new((jpeg, prompt, schema, ct) => AskAsync(verifyModel, [jpeg], prompt, schema, ct), language);

    /// <summary>The description: the proposing model, all frames in one question.</summary>
    public Task<JsonDocument> DescribeAsync(IReadOnlyList<byte[]> frames, string prompt, JsonObject schema, CancellationToken ct) =>
        AskAsync(proposeModel, frames, prompt, schema, ct);

    public Task<JsonDocument> ProposeAsync(byte[] jpeg, string prompt, JsonObject schema, CancellationToken ct) =>
        AskAsync(proposeModel, [jpeg], prompt, schema, ct);

    public Task<JsonDocument> ProposeSecondAsync(byte[] jpeg, string prompt, JsonObject schema, CancellationToken ct) =>
        AskAsync(verifyModel, [jpeg], prompt, schema, ct);

    public Task<double> VerifyAsync(byte[] jpeg, string question, CancellationToken ct) => YesAsync(verifyModel, jpeg, question, ct);

    public Task<double> CrossCheckAsync(byte[] jpeg, string question, CancellationToken ct) => YesAsync(proposeModel, jpeg, question, ct);

    private async Task<JsonDocument> AskAsync(string model, IReadOnlyList<byte[]> jpegs, string prompt, JsonObject schema, CancellationToken ct)
    {
        if (gate is not null)
        {
            await gate.EnterAsync(model, ct).ConfigureAwait(false);
        }
        return await client.AskJsonAsync(model, jpegs, prompt, schema, ct).ConfigureAwait(false);
    }

    private async Task<double> YesAsync(string model, byte[] jpeg, string question, CancellationToken ct)
    {
        if (gate is not null)
        {
            await gate.EnterAsync(model, ct).ConfigureAwait(false);
        }
        return await client.YesProbabilityAsync(model, jpeg, question, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Precision-first tagging (as good as no wrong tags):
/// <list type="number">
/// <item>Stage 1 proposes an image type and terms - only words from the vocabulary (JSON-schema enum).</item>
/// <item>Stage 2 asks one yes/no question per candidate; a tag is set only if P(Ja) &gt;= <see cref="Threshold"/>.</item>
/// <item>Sensitive tags (listed occasions, every franchise and celebrity) need BOTH models &gt;= <see cref="SensitiveThreshold"/>;
///       for all other tags the other model has a veto (&lt; <see cref="VetoThreshold"/> = clearly no = no tag).</item>
/// <item>Franchises only for a confirmed Meme/Comic/Screenshot/Grafik, celebrities only for a confirmed Meme/Screenshot -
///       never on own photos; with names on every image type (a setting) on every type, checked the same way. Unknown
///       names are only collected for the approval list, never from own photos.</item>
/// <item>At most <see cref="MaxTags"/> tags, the most certain ones; in doubt none.</item>
/// </list>
/// For videos every frame is proposed on; a candidate counts if one frame confirms it.
/// </summary>
public sealed class TagPipeline(Vocabulary vocab, Strictness strictness = Strictness.Normal, ModelIdentity? models = null,
    bool namesOnAllTypes = false)
{
    // The thresholds of the strictness level "Normal" (measured p5 values); stricter levels: see <see cref="PipelineLimits"/>.
    public const double Threshold = 0.95;
    public const double SensitiveThreshold = 0.98;

    /// <summary>The other model's veto for non-sensitive tags: below this it clearly says no and the tag is dropped.</summary>
    public const double VetoThreshold = 0.5;
    public const int MaxTags = 8;
    public const int MaxProposedTerms = 12;
    public const int MaxNames = 3;
    public const int MaxTopics = 3;

    /// <summary>
    /// Version of the decision logic, stored with every result; a change means every file gets analysed again.
    /// Vocabulary changes are tracked separately (<see cref="VocabularyFingerprint"/>, <see cref="VocabularyChanges"/>):
    /// they re-analyse only the files they can plausibly affect. Older versions had the vocabulary version in it
    /// ("p5-v5"; migrated to "p5").
    /// </summary>
    public const string LogicVersion = "p5"; // p2: meme topics, templates, OCR text; p3: topics also from the meme text; p4: both models propose, every type checked, text read for every file (greetings), sharper Screenshot; p5: veto of the other model

    /// <summary>Part of the version with names on every image type (before the models' part, which must stay last).</summary>
    public const string NamesOnAllTypesSuffix = "-namen";

    /// <summary>
    /// Logic version, tag language, strictness level, names on every image type and models ("p5", "p5-streng", "p5-en",
    /// "p5-en-streng", "p5-namen", "p5-m1a2b3c4d"): another language, level, name rule or model = analyse again. German,
    /// "Normal", names only on the usual image types and the measured models have no suffix (the measured p5 analyses
    /// stay valid).
    /// </summary>
    public string Version { get; } = VersionFor(vocab.Language, strictness, models, namesOnAllTypes);

    /// <summary>The models of this pipeline; without one given: the default names, digests not read (= the measured pair).</summary>
    public ModelIdentity Models { get; } = models ?? ModelIdentity.From(OllamaSettings.Default, null);

    /// <summary>
    /// The <see cref="Version"/> a pipeline with this tag language, strictness, models and name rule has (without loading
    /// a vocabulary).
    /// </summary>
    public static string VersionFor(string tagLanguage, Strictness strictness, ModelIdentity? models = null, bool namesOnAllTypes = false) =>
        LogicVersion + ModelPrompts.For(tagLanguage).VersionSuffix + PipelineLimits.For(strictness).VersionSuffix
        + (namesOnAllTypes ? NamesOnAllTypesSuffix : "")
        + (models ?? ModelIdentity.From(OllamaSettings.Default, null)).VersionSuffix;

    public Strictness Strictness => strictness;

    /// <summary>
    /// Names (franchises, celebrities) on every image type, checked as before; unknown names then come from everything
    /// but still images that are photos (or of unknown type). Off: only on the types the vocabulary allows them on.
    /// </summary>
    public bool NamesOnAllTypes => namesOnAllTypes;

    /// <summary>The thresholds in effect (strictness level).</summary>
    public PipelineLimits Limits { get; } = PipelineLimits.For(strictness);

    public Vocabulary Vocabulary => vocab;

    /// <summary>The texts the models are asked, in the tag language of the vocabulary.</summary>
    public ModelPrompts Prompts { get; } = ModelPrompts.For(vocab.Language);

    /// <summary>The vocabulary this pipeline uses (stored with every result).</summary>
    public string VocabularyFingerprint { get; } = VocabularyChanges.Fingerprint(vocab);

    /// <summary>Stage 1 prompt (both models); with names on every image type its two name lines say so.</summary>
    public string ProposalPrompt => namesOnAllTypes ? Prompts.ProposalPromptAllNames : Prompts.ProposalPrompt;

    private ProposalFields Fields => Prompts.Fields;

    /// <summary>The yes/no question for one candidate (an image type is asked with its definition).</summary>
    public string Question(string tag, CandidateKind kind) =>
        Prompts.Question(tag, kind, kind == CandidateKind.Type ? vocab.KeyOf(tag) : null);

    /// <summary>A probability as stored in a rejection reason ("40%"; reasons are English like the log).</summary>
    private static string Percent(double p) => (p * 100).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";

    public JsonObject ProposalSchema()
    {
        static JsonObject EnumArray(IEnumerable<string> values, int max) => new()
        {
            ["type"] = "array",
            ["maxItems"] = max,
            ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. values.Select(v => (JsonNode)v)]) },
        };
        static JsonObject FreeArray(int max) => new()
        {
            ["type"] = "array",
            ["maxItems"] = max,
            ["items"] = new JsonObject { ["type"] = "string", ["maxLength"] = Vocabulary.MaxLength },
        };
        var props = new JsonObject
        {
            [Fields.Type] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. vocab.ImageTypes.Select(t => (JsonNode)t)]) },
        };
        void Known(string name, IReadOnlyCollection<string> values, int max)
        {
            if (values.Count > 0) // an empty enum is not a valid schema; the field is then simply absent
            {
                props[name] = EnumArray(values, max);
            }
        }
        Known(Fields.Contents, [.. vocab.CategoryTerms], MaxProposedTerms);
        void Free(string name, AnalysisArea area, int max)
        {
            if (vocab.IsAreaEnabled(area)) // a switched-off area is not asked for at all
            {
                props[name] = FreeArray(max);
            }
        }
        Known(Fields.Franchises, vocab.Franchises, MaxNames);
        Free(Fields.OtherFranchises, AnalysisArea.Franchises, MaxNames);
        Known(Fields.People, vocab.Celebrities, MaxNames);
        Free(Fields.OtherPeople, AnalysisArea.Celebrities, MaxNames);
        Known(Fields.Topics, vocab.MemeTopics, MaxTopics);
        Known(Fields.Template, vocab.MemeTemplates, 1);
        Free(Fields.OtherTemplate, AnalysisArea.Templates, 1);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray([.. props.Select(p => (JsonNode)p.Key)]),
        };
    }

    /// <summary>Stage 1 answer, reduced to what the vocabulary allows (the JSON schema restricts the model already; enforced here too).</summary>
    internal sealed record Proposal(string? Type, List<string> Contents, List<string> Franchises, List<string> OtherFranchises,
        List<string> People, List<string> OtherPeople)
    {
        public List<string> Topics { get; init; } = [];
        public List<string> Templates { get; init; } = [];
        public List<string> OtherTemplates { get; init; } = [];
    }

    internal Proposal ParseProposal(JsonElement root)
    {
        List<string> Known(string name, IEnumerable<string> allowed, int max)
        {
            var set = allowed.ToHashSet(StringComparer.Ordinal);
            return [.. Strings(root, name).Where(set.Contains).Distinct(StringComparer.Ordinal).Take(max)];
        }
        // A free name that is an alias of a known name (added when a name was approved under a different spelling)
        // counts as that known name. A free name that only differs in letter case is dropped (unchanged since p5).
        string? ByAlias(string free, IReadOnlyList<string> known) =>
            vocab.Aliases.TryGetValue(free, out var target) && known.Contains(target, StringComparer.Ordinal) ? target : null;
        List<string> KnownNames(string name, string freeName, IReadOnlyList<string> allowed, int max) =>
            [.. Known(name, allowed, max).Concat(Strings(root, freeName).Select(s => ByAlias(s.Trim(), allowed)).OfType<string>())
                .Distinct(StringComparer.Ordinal).Take(max)];
        List<string> Free(string name, IReadOnlyList<string> known, AnalysisArea area) => !vocab.IsAreaEnabled(area) ? [] :
            [.. Strings(root, name).Select(s => s.Trim()).Where(Vocabulary.IsValidTag)
                .Where(s => !known.Contains(s, StringComparer.OrdinalIgnoreCase) && ByAlias(s, known) is null)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxNames)];

        var f = Fields;
        var type = root.TryGetProperty(f.Type, out var t) && t.ValueKind == JsonValueKind.String && vocab.ImageTypes.Contains(t.GetString()!)
            ? t.GetString() : null;
        return new Proposal(type,
            Known(f.Contents, vocab.CategoryTerms, MaxProposedTerms),
            KnownNames(f.Franchises, f.OtherFranchises, vocab.Franchises, MaxNames), Free(f.OtherFranchises, vocab.Franchises, AnalysisArea.Franchises),
            KnownNames(f.People, f.OtherPeople, vocab.Celebrities, MaxNames), Free(f.OtherPeople, vocab.Celebrities, AnalysisArea.Celebrities))
        {
            Topics = Known(f.Topics, vocab.MemeTopics, MaxTopics),
            Templates = KnownNames(f.Template, f.OtherTemplate, vocab.MemeTemplates, 1),
            OtherTemplates = [.. Free(f.OtherTemplate, vocab.MemeTemplates, AnalysisArea.Templates).Take(1)],
        };
    }

    private static IEnumerable<string> Strings(JsonElement root, string name) =>
        root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)
            : [];

    public async Task<AnalysisResult> AnalyzeAsync(IReadOnlyList<byte[]> frames, IVisionBackend backend, CancellationToken ct = default) =>
        await AnalyzeAsync(frames, backend, null, ct).ConfigureAwait(false);

    public async Task<AnalysisResult> AnalyzeAsync(IReadOnlyList<byte[]> frames, IVisionBackend backend, ITextReader? textReader, CancellationToken ct = default) =>
        await AnalyzeAsync(frames, backend, textReader, video: false, ct).ConfigureAwait(false);

    /// <param name="video">The frames come from a video (unknown names are collected from videos of every image type
    /// when names are allowed on every type).</param>
    /// <remarks>
    /// The requests are grouped by model, so that a file needs two model switches when only one model fits into the
    /// graphics memory at a time: the proposing model proposes on every frame; the checking model proposes, checks the
    /// image type, reads the text and checks every candidate; the proposing model then cross-checks the confirmed ones
    /// (the description of the run follows with the same model). A meme whose text asks for topics adds one round: the
    /// proposing model finds topics in the text, the checking model checks the new ones. The answers are put together
    /// in the order of the steps below, so the result does not depend on the order of the requests.
    /// </remarks>
    public async Task<AnalysisResult> AnalyzeAsync(IReadOnlyList<byte[]> frames, IVisionBackend backend, ITextReader? textReader, bool video,
        CancellationToken ct = default)
    {
        if (frames.Count == 0)
        {
            throw new ArgumentException("no frames", nameof(frames));
        }
        var schema = ProposalSchema();
        // both models propose on every frame; everything is verified below
        var first = new List<Proposal>();
        foreach (var f in frames)
        {
            using var doc = await backend.ProposeAsync(f, ProposalPrompt, schema, ct).ConfigureAwait(false);
            first.Add(ParseProposal(doc.RootElement));
        }
        var second = new List<Proposal>();
        foreach (var f in frames)
        {
            using var doc = await backend.ProposeSecondAsync(f, ProposalPrompt, schema, ct).ConfigureAwait(false);
            second.Add(ParseProposal(doc.RootElement));
        }
        // frame by frame, the proposing model's first: this order decides ties (votes, the tag limit)
        var proposals = first.Zip(second).SelectMany(p => new[] { p.First, p.Second }).ToList();

        var candidates = new List<Candidate>();

        // 1. Image type: every proposed type other than the photo type is checked (most votes first); the confirmed one
        //    with the highest P wins, a second confirmed type is not tagged. The photo type is never a tag and needs no
        //    check (it is the restrictive case): if no other type is confirmed and a model said "photo", the image counts
        //    as a photo; otherwise the type stays unknown.
        var votes = proposals.Select(p => p.Type).OfType<string>().GroupBy(x => x, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        string? type = null;
        double? typeP = null;
        var typeCandidates = new List<Candidate>();
        foreach (var t in votes.Where(t => t != vocab.PhotoType))
        {
            var p = await MaxOverFramesAsync(frames, Question(t, CandidateKind.Type), backend.VerifyAsync, Limits.Threshold, ct).ConfigureAwait(false);
            typeCandidates.Add(new Candidate(t, CandidateKind.Type, p, null, p >= Limits.Threshold, p >= Limits.Threshold ? null : "not confirmed"));
            if (p >= Limits.Threshold && p > (typeP ?? 0))
            {
                (type, typeP) = (t, p);
            }
        }
        // A confirmed type that must not become a tag (blocked, or image type tags switched off) still decides what is
        // allowed below - only the tag is dropped.
        candidates.AddRange(typeCandidates.Select(c =>
            !c.Accepted ? c
            : c.Tag != type ? c with { Accepted = false, Reason = $"other image type more certain ({type})" }
            : !vocab.IsTypeTaggable(c.Tag) ? c with { Accepted = false, Reason = vocab.IsAreaEnabled(AnalysisArea.ImageTypeTags) ? "blocked" : "image type tags switched off" }
            : c));
        if (type is null && votes.Contains(vocab.PhotoType))
        {
            type = vocab.PhotoType;
        }
        var franchiseAllowed = namesOnAllTypes || (type is not null && vocab.FranchiseTypes.Contains(type));
        var celebrityAllowed = namesOnAllTypes || (type is not null && vocab.CelebrityTypes.Contains(type));
        // names nobody approved yet: never from own photos (a still image of the photo type or of unknown type)
        var unknownFranchises = namesOnAllTypes ? video || (type is not null && type != vocab.PhotoType) : franchiseAllowed;
        var unknownCelebrities = namesOnAllTypes ? video || (type is not null && type != vocab.PhotoType) : celebrityAllowed;
        var topicAllowed = type is not null && vocab.TopicTypes.Contains(type);
        var templateAllowed = type is not null && type == vocab.MemeType;

        // Text written in the image - read, not guessed, for every file (greeting clips are often classified as photos):
        // stored as searchable text; greetings ("Gute Nacht") found in it become candidates; for memes/comics it is also
        // used to find topics (topic words in the text, and stage 1 asked again with the text). Every candidate from the
        // text is still checked on the image.
        var text = textReader is not null ? await textReader.ReadAsync(frames, ct).ConfigureAwait(false) : null;
        var topics = proposals.SelectMany(p => p.Topics).ToList();
        var askTopics = topicAllowed && !string.IsNullOrWhiteSpace(text) && vocab.MemeTopics.Count > 0;
        if (askTopics)
        {
            topics.AddRange(TopicsInText(text!));
        }

        // 2. Content terms (union over frames and both models, in proposal order), then greetings found in the text.
        var contents = proposals.SelectMany(p => p.Contents).ToList();
        if (!string.IsNullOrWhiteSpace(text))
        {
            contents.AddRange(GreetingsInText(text));
        }

        // 3. Franchises and celebrities from the vocabulary - only for the right image types (every type with names on
        //    all types); then topics and templates.
        IEnumerable<(string Tag, CandidateKind Kind, bool Allowed)> Steps() =>
            new[]
            {
                (Tags: contents.AsEnumerable(), Kind: CandidateKind.Content, Allowed: true),
                (Tags: proposals.SelectMany(p => p.Franchises), Kind: CandidateKind.Franchise, Allowed: franchiseAllowed),
                (Tags: proposals.SelectMany(p => p.People), Kind: CandidateKind.Celebrity, Allowed: celebrityAllowed),
                (Tags: topics.AsEnumerable(), Kind: CandidateKind.Topic, Allowed: topicAllowed),
                (Tags: proposals.SelectMany(p => p.Templates), Kind: CandidateKind.Template, Allowed: templateAllowed),
            }.SelectMany(g => g.Tags.Distinct(StringComparer.Ordinal).Select(tag => (tag, g.Kind, g.Allowed)));

        var checks = new Dictionary<(CandidateKind, string), Check>();
        async Task CheckNewAsync()
        {
            foreach (var (tag, kind, allowed) in Steps())
            {
                if (allowed && !checks.ContainsKey((kind, tag)))
                {
                    checks[(kind, tag)] = await CheckAsync(tag, kind, frames, backend, ct).ConfigureAwait(false);
                }
            }
        }
        await CheckNewAsync().ConfigureAwait(false);
        if (askTopics)
        {
            // stage 1 asked again with the text; its topics are checked like all others
            using (var doc = await backend.ProposeAsync(frames[0], TopicPrompt(text!), TopicSchema(), ct).ConfigureAwait(false))
            {
                topics.AddRange(Strings(doc.RootElement, Fields.Topics).Where(vocab.MemeTopics.Contains).Take(MaxTopics));
            }
            await CheckNewAsync().ConfigureAwait(false);
        }
        foreach (var (tag, kind, allowed) in Steps())
        {
            if (allowed && checks[(kind, tag)] is { Confirmed: true, Cross: null } c)
            {
                c.Cross = await MaxOverFramesAsync(frames, c.Question, backend.CrossCheckAsync, c.Needed, ct).ConfigureAwait(false);
            }
        }
        candidates.AddRange(Steps().Select(s => s.Allowed
            ? checks[(s.Kind, s.Tag)].Result()
            : new Candidate(s.Tag, s.Kind, null, null, false, "image type does not fit")));

        // 4. Unknown names: only collected (approval list), never tagged; and only where they would be allowed at all.
        var unknown = new List<UnknownName>();
        if (unknownFranchises)
        {
            unknown.AddRange(proposals.SelectMany(p => p.OtherFranchises).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new UnknownName(n, CandidateKind.Franchise)));
        }
        if (unknownCelebrities)
        {
            unknown.AddRange(proposals.SelectMany(p => p.OtherPeople).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new UnknownName(n, CandidateKind.Celebrity)));
        }
        if (templateAllowed)
        {
            unknown.AddRange(proposals.SelectMany(p => p.OtherTemplates).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new UnknownName(n, CandidateKind.Template)));
        }

        // 5. At most MaxTags: the type first, then the most certain ones (stable: proposal order on ties).
        var keep = candidates.Where(c => c.Accepted)
            .Select((c, i) => (c, i))
            .OrderByDescending(x => x.c.Kind == CandidateKind.Type)
            .ThenByDescending(x => Math.Min(x.c.PVerify ?? 0, x.c.PCross ?? 1))
            .ThenBy(x => x.i)
            .Take(Limits.MaxTags)
            .Select(x => x.c)
            .ToHashSet();
        var final = candidates.Select(c => c.Accepted && !keep.Contains(c) ? c with { Accepted = false, Reason = $"more than {Limits.MaxTags} tags" } : c).ToList();
        return new AnalysisResult(type, typeP, final, unknown, frames.Count) { Text = string.IsNullOrWhiteSpace(text) ? null : text };
    }

    /// <summary>Topic words that appear in the text as words (or word beginnings: "Montag" in "montags").</summary>
    internal IEnumerable<string> TopicsInText(string text) => vocab.MemeTopics.Where(t => HasTopicWord(text, t));

    /// <summary>The topic word appears in the text as a word or word beginning (any letter case).</summary>
    public static bool HasTopicWord(string text, string topic) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, $@"(?<![\p{{L}}]){System.Text.RegularExpressions.Regex.Escape(topic)}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Greetings of the vocabulary group <see cref="Vocabulary.GreetingsGroup"/> that appear in the text as whole words
    /// (letter case, punctuation and line breaks do not matter: "ICH WÜNSCHE DIR EINEN\nSCHÖNEN ABEND!"), also through
    /// one of their aliases ("GOOD NIGHT" → "Gute Nacht"; English memes). Each greeting once.
    /// </summary>
    internal IEnumerable<string> GreetingsInText(string text) =>
        vocab.Greetings.Where(g => HasWords(text, g))
            .Concat(vocab.GreetingAliases.Where(a => HasWords(text, a.Key)).Select(a => a.Value))
            .Distinct(StringComparer.Ordinal);

    /// <summary>The phrase appears in the text as whole words (letter case, punctuation and line breaks do not matter).</summary>
    public static bool HasWords(string text, string phrase)
    {
        static string Words(string s) => " " + string.Join(' ', new string([.. s.Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
        return Words(text).Contains(Words(phrase), StringComparison.Ordinal);
    }

    internal string TopicPrompt(string text) => Prompts.TopicPrompt(text);

    internal JsonObject TopicSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            [Fields.Topics] = new JsonObject
            {
                ["type"] = "array",
                ["maxItems"] = MaxTopics,
                ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. vocab.MemeTopics.Select(t => (JsonNode)t)]) },
            },
        },
        ["required"] = new JsonArray(Fields.Topics),
    };

    /// <summary>
    /// One candidate between the check model's answer and the other model's second opinion. The second opinion is asked
    /// only for a confirmed candidate: for sensitive tags it must agree at the strict threshold; for all other tags it
    /// only has a veto (it must not clearly say no). Measured on a reviewed trial: veto at 0.5 stopped all 3 tags the
    /// user marked wrong and kept 122 of 123 correct ones.
    /// </summary>
    private sealed class Check(string tag, CandidateKind kind, bool sensitive, double threshold, double needed, string question, double p)
    {
        public string Question => question;

        /// <summary>What the other model must reach.</summary>
        public double Needed => needed;

        public bool Confirmed => p >= threshold;

        public double? Cross { get; set; }

        public Candidate Result() =>
            !Confirmed ? new Candidate(tag, kind, p, null, false, $"check model {Percent(p)}")
            : Cross is not { } cross ? throw new InvalidOperationException($"no cross-check for the confirmed candidate {tag}")
            : cross >= needed ? new Candidate(tag, kind, p, cross, true, null)
            : new Candidate(tag, kind, p, cross, false, sensitive ? $"sensitive: cross-check {Percent(cross)}" : $"cross-check {Percent(cross)}");
    }

    /// <summary>The check model's answer for one candidate (the second opinion follows in <see cref="Check.Cross"/>).</summary>
    private async Task<Check> CheckAsync(string tag, CandidateKind kind, IReadOnlyList<byte[]> frames, IVisionBackend backend, CancellationToken ct)
    {
        var sensitive = kind is CandidateKind.Franchise or CandidateKind.Celebrity or CandidateKind.Template || vocab.IsSensitive(tag);
        var threshold = sensitive ? Limits.SensitiveThreshold : Limits.Threshold;
        var question = Question(tag, kind);
        var p = await MaxOverFramesAsync(frames, question, backend.VerifyAsync, threshold, ct).ConfigureAwait(false);
        return new Check(tag, kind, sensitive, threshold, sensitive ? threshold : Limits.VetoThreshold, question, p);
    }

    private static async Task<double> MaxOverFramesAsync(IReadOnlyList<byte[]> frames, string question,
        Func<byte[], string, CancellationToken, Task<double>> ask, double enough, CancellationToken ct)
    {
        var best = 0.0;
        foreach (var f in frames)
        {
            best = Math.Max(best, await ask(f, question, ct).ConfigureAwait(false));
            if (best >= enough)
            {
                break; // one confirming frame is enough
            }
        }
        return best;
    }
}

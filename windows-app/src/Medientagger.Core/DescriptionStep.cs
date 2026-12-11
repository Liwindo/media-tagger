using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Medientagger.Core;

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
/// the user's review of the sample measures it (its own error rate).
/// </summary>
public sealed class DescriptionStep(Vocabulary vocab, ModelIdentity? models = null)
{
    /// <summary>Version of the questions and rules; a change describes every file again (the tags stay).</summary>
    public const string LogicVersion = "d1";

    /// <summary>Longest stored sentence (characters); the model is asked for at most 15 or 20 words.</summary>
    public const int MaxLength = 200;

    private DescriptionPrompts Prompts { get; } = ModelPrompts.For(vocab.Language).Description;

    /// <summary>
    /// Logic version, tag language and models ("d1", "d1-en", "d1-m1a2b3c4d"): the sentence is written in the tag
    /// language by the proposing model.
    /// </summary>
    public string Version { get; } = VersionFor(vocab.Language, models);

    /// <summary>The <see cref="Version"/> for this tag language and these models (without loading a vocabulary).</summary>
    public static string VersionFor(string tagLanguage, ModelIdentity? models = null) =>
        LogicVersion + ModelPrompts.For(tagLanguage).VersionSuffix + (models ?? ModelIdentity.From(OllamaSettings.Default, null)).VersionSuffix;

    /// <summary>The variant for a file of this image type (as the tag analysis found it; null = unknown).</summary>
    public DescriptionVariant VariantFor(string? imageType, bool video) =>
        imageType is not null && vocab.MemeType.Length > 0 && imageType == vocab.MemeType ? DescriptionVariant.Meme
        : video ? DescriptionVariant.None
        : DescriptionVariant.Plain;

    /// <summary>The question for a variant; for the frames of a video with a sentence saying so first.</summary>
    public string Prompt(DescriptionVariant variant, bool video) =>
        (video ? Prompts.VideoIntro : "") + (variant == DescriptionVariant.Meme ? Prompts.Meme : Prompts.Plain);

    /// <summary>The sentence for the frames of one file; "" for <see cref="DescriptionVariant.None"/> or an empty answer.</summary>
    public async Task<string> DescribeAsync(IReadOnlyList<byte[]> frames, DescriptionVariant variant, bool video, IDescriber describer,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(describer);
        if (variant == DescriptionVariant.None)
        {
            return "";
        }
        if (frames.Count == 0)
        {
            throw new ArgumentException("no frames", nameof(frames));
        }
        using var doc = await describer.DescribeAsync(frames, Prompt(variant, video), Prompts.Schema(), ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var text = root.ValueKind == JsonValueKind.Object && root.TryGetProperty(Prompts.Field, out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString() ?? "" : "";
        return Clean(text);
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

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Medientagger.Core;

/// <summary>
/// Reads the text written in an image with the local vision model (transcription), one call per frame.
/// Measured on reviewed trial files: Windows OCR read none of 5 greeting clips, the vision models all 5, and the text of
/// memes more completely.
/// A frame whose answer fails (e.g. runaway answer cut off at the token limit) simply contributes no text.
/// The text is stored for search and used to find topics and greetings; tags from it are still checked on the image.
/// </summary>
public sealed class VisionTextReader(Func<byte[], string, JsonObject, CancellationToken, Task<JsonDocument>> ask, string language = Vocabulary.German) : ITextReader
{
    /// <summary>The transcription prompt in the tag language (<see cref="ModelPrompts.TextReaderPrompt"/>).</summary>
    public string Prompt { get; } = ModelPrompts.For(language).TextReaderPrompt;

    public const int MaxChars = 400;

    public static VisionTextReader For(OllamaClient client, string model, string language) =>
        new((jpeg, prompt, schema, ct) => client.AskJsonAsync(model, [jpeg], prompt, schema, ct), language);

    public static JsonObject Schema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string", ["maxLength"] = MaxChars } },
        ["required"] = new JsonArray("text"),
    };

    public async Task<string?> ReadAsync(IReadOnlyList<byte[]> frames, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var f in frames)
        {
            try
            {
                using var doc = await ask(f, Prompt, Schema(), ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    var text = t.GetString()!;
                    lines.AddRange((text.Length > MaxChars ? text[..MaxChars] : text).Split('\n'));
                }
            }
            catch (VisionException)
            {
                // no text from this frame; the run continues (model errors of the analysis itself are counted elsewhere)
            }
        }
        var clean = TextCleanup.Clean(lines);
        return clean.Length == 0 ? null : clean;
    }
}

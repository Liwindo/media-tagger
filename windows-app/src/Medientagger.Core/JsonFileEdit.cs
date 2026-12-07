using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// Targeted changes of a JSON file with comments (config.json, vocabulary.json): only the changed values are replaced
/// or inserted, comments, layout and order stay. Offsets are UTF-8 byte offsets of the same text. The result is written
/// to a temporary file, checked by the caller and only then replaces the original.
/// </summary>
internal static class JsonFileEdit
{
    public sealed record Edit(int Start, int End, string Text);

    private sealed record Property(int ValueStart, int ValueEnd, int LastChildEnd);

    private static readonly JsonSerializerOptions StringOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(string s) => JsonSerializer.Serialize(s, StringOptions);

    public static string JsonArray(IEnumerable<string> items) => "[" + string.Join(", ", items.Select(Json)) + "]";

    /// <summary>
    /// Applies the edits (computed on the current text) and replaces the file only if <paramref name="check"/> accepts the
    /// result (called with the path of the written temporary file; it throws or returns false to refuse).
    /// </summary>
    public static void Apply(string path, Func<string, List<Edit>> edits, Func<string, bool> check, string refusal)
    {
        var original = File.ReadAllBytes(path);
        var bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bom ? original[3..] : original);
        var bytes = Encoding.UTF8.GetBytes(text).ToList();
        foreach (var e in edits(text).OrderByDescending(e => e.Start))
        {
            bytes.RemoveRange(e.Start, e.End - e.Start);
            bytes.InsertRange(e.Start, Encoding.UTF8.GetBytes(e.Text));
        }
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, [.. (bom ? Encoding.UTF8.Preamble.ToArray() : []), .. bytes]);
        try
        {
            if (!check(tmp))
            {
                throw new ConfigException(refusal);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>Byte ranges of every top-level property value.</summary>
    private static Dictionary<string, Property> TopLevel(string text, out int rootEnd) => TopLevel(text, out rootEnd, out _);

    /// <param name="rootEnd">End of the last top-level value (-1: no property).</param>
    /// <param name="rootOpen">Position right after the root object's "{" (-1: no object).</param>
    private static Dictionary<string, Property> TopLevel(string text, out int rootEnd, out int rootOpen)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var props = new Dictionary<string, Property>(StringComparer.Ordinal);
        rootEnd = -1;
        rootOpen = -1;
        int lastValueEnd = -1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 0)
            {
                rootOpen = (int)reader.BytesConsumed;
            }
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
            {
                var name = reader.GetString()!;
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                var lastChild = -1;
                if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                {
                    var depth = reader.CurrentDepth;
                    while (reader.Read() && !(reader.CurrentDepth == depth && reader.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject))
                    {
                        if (reader.CurrentDepth == depth + 1 && reader.TokenType is not JsonTokenType.PropertyName)
                        {
                            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                            {
                                reader.Skip();
                            }
                            lastChild = (int)reader.BytesConsumed;
                        }
                    }
                }
                lastValueEnd = (int)reader.BytesConsumed;
                props[name] = new Property(start, lastValueEnd, lastChild);
            }
            else if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 0)
            {
                rootEnd = lastValueEnd;
            }
        }
        return props;
    }

    /// <summary>Replaces the value of a top-level property (or adds the property).</summary>
    public static Edit Replace(string text, string property, string value)
    {
        var props = TopLevel(text, out _);
        return props.TryGetValue(property, out var p)
            ? new Edit(p.ValueStart, p.ValueEnd, value)
            : NewProperty(text, property, value);
    }

    /// <summary>Appends an item (or several, comma-separated) to a top-level array (created if missing).</summary>
    public static Edit Append(string text, string property, string item)
    {
        var props = TopLevel(text, out _);
        if (!props.TryGetValue(property, out var p))
        {
            return NewProperty(text, property, "[" + item + "]");
        }
        return p.LastChildEnd < 0
            ? new Edit(p.ValueStart, p.ValueEnd, "[" + item + "]")
            : new Edit(p.LastChildEnd, p.LastChildEnd, ", " + item);
    }

    /// <summary>Appends a member ("key": value) to a top-level object (created if missing).</summary>
    public static Edit AppendProperty(string text, string property, string member)
    {
        var props = TopLevel(text, out _);
        if (!props.TryGetValue(property, out var p))
        {
            return NewProperty(text, property, "{ " + member + " }");
        }
        return p.LastChildEnd < 0
            ? new Edit(p.ValueStart, p.ValueEnd, "{ " + member + " }")
            : new Edit(p.LastChildEnd, p.LastChildEnd, ", " + member);
    }

    /// <summary>
    /// Appends an item (or several, comma-separated) to the array <paramref name="member"/> of the top-level object
    /// <paramref name="property"/> ("categories": { "Tiere": [...] }); the member is added to the object if missing.
    /// </summary>
    public static Edit AppendToMember(string text, string property, string member, string item)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var inProperty = false;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }
            if (reader.CurrentDepth == 1)
            {
                inProperty = reader.GetString() == property;
            }
            else if (inProperty && reader.CurrentDepth == 2 && reader.GetString() == member)
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartArray)
                {
                    throw new ConfigException(LocalText.Of(nameof(Strings.Json_Unreadable)));
                }
                var start = (int)reader.TokenStartIndex;
                var depth = reader.CurrentDepth;
                var lastChild = -1;
                while (reader.Read() && !(reader.CurrentDepth == depth && reader.TokenType == JsonTokenType.EndArray))
                {
                    if (reader.CurrentDepth == depth + 1)
                    {
                        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                        {
                            reader.Skip();
                        }
                        lastChild = (int)reader.BytesConsumed;
                    }
                }
                return lastChild < 0
                    ? new Edit(start, (int)reader.BytesConsumed, "[" + item + "]")
                    : new Edit(lastChild, lastChild, ", " + item);
            }
        }
        return AppendProperty(text, property, $"{Json(member)}: [{item}]");
    }

    private static Edit NewProperty(string text, string property, string value)
    {
        var props = TopLevel(text, out var rootEnd, out var rootOpen);
        if (props.Count == 0 && rootOpen >= 0)
        {
            return new Edit(rootOpen, rootOpen, $"\n  {Json(property)}: {value}\n"); // empty object: no comma
        }
        if (rootEnd < 0)
        {
            throw new ConfigException(LocalText.Of(nameof(Strings.Json_Unreadable)));
        }
        return new Edit(rootEnd, rootEnd, $",\n\n  {Json(property)}: {value}");
    }
}

using System.Text.Json;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// Parts of the analysis the user can switch off (solution assistant and setup): their terms are
/// never proposed or tagged, their unknown names are not collected. Image types are always recognised (they decide
/// whether names and topics are allowed); <see cref="ImageTypeTags"/> only stops them from becoming tags.
/// </summary>
public enum AnalysisArea
{
    Celebrities,
    Franchises,
    Templates,
    Topics,
    Greetings,
    ImageTypeTags,
}

/// <summary>
/// What goes to Nextcloud besides the tags: on (default), off (what is on the server stays) or remove (off, and the
/// sentences or texts this app put on the server are taken off at the next synchronisation).
/// </summary>
public enum ContentSwitch
{
    On,
    Off,
    Remove,
}

/// <summary>How certain both models must be (solution assistant step 2). Stricter = a subset of the tags.</summary>
public enum Strictness
{
    Normal,
    Strict,
    VeryStrict,
}

/// <summary>The thresholds of one strictness level (see <see cref="TagPipeline"/>).</summary>
public sealed record PipelineLimits(double Threshold, double SensitiveThreshold, double VetoThreshold, int MaxTags, string VersionSuffix)
{
    /// <summary>
    /// Normal = the measured p5 values. Strict and very strict raise every threshold; the other model's veto rises too
    /// (measured on 123 correct tags: veto 0.8 kept 118, 0.95 kept 110). Very strict also allows only 5 tags.
    /// A different level is a different pipeline version: the files are analysed again (before the full run only the sample).
    /// </summary>
    public static PipelineLimits For(Strictness s) => s switch
    {
        Strictness.Strict => new(0.98, 0.99, 0.8, TagPipeline.MaxTags, "-streng"),
        Strictness.VeryStrict => new(0.99, 0.995, 0.95, 5, "-sehrstreng"),
        _ => new(TagPipeline.Threshold, TagPipeline.SensitiveThreshold, TagPipeline.VetoThreshold, TagPipeline.MaxTags, ""),
    };
}

/// <summary>
/// config.json → analysis: { "strictness": "normal" | "strict" | "very-strict", "disabledAreas": [ … ],
/// "tagLanguage": "de" | "en", "maxErrorPercent": 0.5 … 20, "namesOnAllTypes": true | false }.
/// </summary>
public sealed record AnalysisSettings(Strictness Strictness, IReadOnlySet<AnalysisArea> DisabledAreas)
{
    public static AnalysisSettings Default { get; } = new(Strictness.Normal, new HashSet<AnalysisArea>());

    /// <summary>
    /// The language of the tags: selects the vocabulary file and the model prompts. Set once
    /// on the first start (= the window language then) and stored, so that another account or Windows language never
    /// re-analyses everything by itself; the user can change it in the setup (with a warning). Missing = German: a
    /// config.json of a version without tag languages belongs to German tags.
    /// </summary>
    public string TagLanguage { get; init; } = Vocabulary.German;

    /// <summary>
    /// The acceptable error rate of the reviewed sample: the full run and the uploads are released below it. Not part
    /// of the pipeline - changing it never re-analyses anything. Missing = 2 % (the fixed value of older versions).
    /// </summary>
    public ErrorLimit ErrorLimit { get; init; } = ErrorLimit.Default;

    /// <summary>
    /// Names (celebrities, franchises) of the vocabulary on every image type, checked like before (both models above
    /// the sensitive threshold); unknown names are then collected from everything but still images of the photo type.
    /// Off = only on the image types of <see cref="Vocabulary.CelebrityTypes"/> / <see cref="Vocabulary.FranchiseTypes"/>.
    /// Part of the pipeline version: switching it re-analyses the analysed files. Missing = off, so an update never
    /// re-analyses by itself; a config.json created on the first start has it on (<see cref="AppLocations.EnsureConfig"/>).
    /// </summary>
    public bool NamesOnAllTypes { get; init; }

    /// <summary>
    /// The one-sentence description: <see cref="ContentSwitch.On"/> describes each file and uploads the released
    /// sentences; otherwise no sentence is written or uploaded (saves the time of the step). Missing = on.
    /// </summary>
    public ContentSwitch Descriptions { get; init; }

    /// <summary>The text read in the image goes to Nextcloud (on) or not; it is read either way (tags need it). Missing = on.</summary>
    public ContentSwitch ImageTexts { get; init; }

    /// <summary>
    /// The user may write an own sentence instead of the models' ("on", missing = on); "off" only hides the editing -
    /// own sentences written before stay, also in Nextcloud.
    /// </summary>
    public bool OwnDescriptions { get; init; } = true;

    /// <summary>Strictness and areas as shipped (the tag language and the error limit do not count: they restrict no tags).</summary>
    public bool IsDefault => Strictness == Strictness.Normal && DisabledAreas.Count == 0;

    /// <summary>
    /// The tag language for a window language: its language part ("de-DE" → "de") if there are tags in it, otherwise
    /// English (like Nextcloud's fallback for untranslated texts).
    /// </summary>
    public static string TagLanguageFor(string uiLanguage)
    {
        var language = uiLanguage.Split('-', '_')[0].ToLowerInvariant();
        return Vocabulary.Languages.Contains(language) ? language : Vocabulary.English;
    }

    public static string Key(Strictness s) => s switch
    {
        Strictness.Strict => "strict",
        Strictness.VeryStrict => "very-strict",
        _ => "normal",
    };

    public static string Key(ContentSwitch s) => s switch
    {
        ContentSwitch.Off => "off",
        ContentSwitch.Remove => "remove",
        _ => "on",
    };

    private static ContentSwitch ParseSwitch(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v))
        {
            return ContentSwitch.On;
        }
        var key = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var value = Enum.GetValues<ContentSwitch>().FirstOrDefault(x => Key(x) == key, (ContentSwitch)(-1));
        return (int)value >= 0 ? value : throw new ConfigException($"analysis.{name} must be \"on\", \"off\" or \"remove\"");
    }

    public static string Key(AnalysisArea a) => a switch
    {
        AnalysisArea.Celebrities => "celebrities",
        AnalysisArea.Franchises => "franchises",
        AnalysisArea.Templates => "templates",
        AnalysisArea.Topics => "topics",
        AnalysisArea.Greetings => "greetings",
        _ => "imageTypes",
    };

    internal static AnalysisSettings Parse(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException("analysis must be an object");
        }
        var strictness = Strictness.Normal;
        if (e.TryGetProperty("strictness", out var s))
        {
            var key = s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            strictness = Enum.GetValues<Strictness>().FirstOrDefault(x => Key(x) == key, (Strictness)(-1));
            if ((int)strictness < 0)
            {
                throw new ConfigException("analysis.strictness must be \"normal\", \"strict\" or \"very-strict\"");
            }
        }
        var areas = new HashSet<AnalysisArea>();
        if (e.TryGetProperty("disabledAreas", out var d))
        {
            if (d.ValueKind != JsonValueKind.Array)
            {
                throw new ConfigException("analysis.disabledAreas must be a list");
            }
            foreach (var item in d.EnumerateArray())
            {
                var key = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                var area = Enum.GetValues<AnalysisArea>().FirstOrDefault(a => Key(a) == key, (AnalysisArea)(-1));
                if ((int)area < 0)
                {
                    throw new ConfigException($"analysis.disabledAreas: unknown area (allowed: {string.Join(", ", Enum.GetValues<AnalysisArea>().Select(Key))})");
                }
                areas.Add(area);
            }
        }
        var language = Vocabulary.German;
        if (e.TryGetProperty("tagLanguage", out var l))
        {
            language = l.ValueKind == JsonValueKind.String && Vocabulary.Languages.Contains(l.GetString()!) ? l.GetString()!
                : throw new ConfigException($"analysis.tagLanguage must be one of: {string.Join(", ", Vocabulary.Languages)}");
        }
        var limit = ErrorLimit.Default;
        if (e.TryGetProperty("maxErrorPercent", out var m))
        {
            limit = (m.ValueKind == JsonValueKind.Number ? ErrorLimit.FromPercent(m.GetDouble()) : null)
                ?? throw new ConfigException("analysis.maxErrorPercent must be a number from 0.5 to 20 with at most one decimal place");
        }
        var namesOnAllTypes = false;
        if (e.TryGetProperty("namesOnAllTypes", out var n))
        {
            namesOnAllTypes = n.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ConfigException("analysis.namesOnAllTypes must be true or false"),
            };
        }
        return new AnalysisSettings(strictness, areas)
        {
            TagLanguage = language,
            ErrorLimit = limit,
            NamesOnAllTypes = namesOnAllTypes,
            Descriptions = ParseSwitch(e, "descriptions"),
            ImageTexts = ParseSwitch(e, "imageTexts"),
            OwnDescriptions = ParseOnOff(e, "ownDescriptions"),
        };
    }

    private static bool ParseOnOff(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || (v.ValueKind == JsonValueKind.String ? v.GetString() : null) switch
        {
            "on" => true,
            "off" => false,
            _ => throw new ConfigException($"analysis.{name} must be \"on\" or \"off\""),
        };

    /// <summary>The value of "analysis" in config.json (areas in a fixed order).</summary>
    public string ToJson() =>
        $"{{ \"strictness\": {JsonFileEdit.Json(Key(Strictness))}, \"disabledAreas\": " +
        JsonFileEdit.JsonArray(Enum.GetValues<AnalysisArea>().Where(DisabledAreas.Contains).Select(Key)) +
        $", \"tagLanguage\": {JsonFileEdit.Json(TagLanguage)}, \"maxErrorPercent\": {ErrorLimit.Json()}" +
        $", \"namesOnAllTypes\": {(NamesOnAllTypes ? "true" : "false")}" +
        (Descriptions == ContentSwitch.On ? "" : $", \"descriptions\": {JsonFileEdit.Json(Key(Descriptions))}") +
        (ImageTexts == ContentSwitch.On ? "" : $", \"imageTexts\": {JsonFileEdit.Json(Key(ImageTexts))}") +
        (OwnDescriptions ? "" : ", \"ownDescriptions\": \"off\"") + " }";

    public bool Equals(AnalysisSettings? other) =>
        other is not null && Strictness == other.Strictness && DisabledAreas.SetEquals(other.DisabledAreas) && TagLanguage == other.TagLanguage
        && ErrorLimit == other.ErrorLimit && NamesOnAllTypes == other.NamesOnAllTypes && Descriptions == other.Descriptions
        && ImageTexts == other.ImageTexts && OwnDescriptions == other.OwnDescriptions;

    public override int GetHashCode() =>
        HashCode.Combine(Strictness, DisabledAreas.Count, TagLanguage, ErrorLimit, NamesOnAllTypes, Descriptions, ImageTexts, OwnDescriptions);

    /// <summary>
    /// Writes the settings into config.json without touching anything else (comments, layout); the result is checked
    /// before it replaces the file.
    /// </summary>
    public static void Save(string configPath, AnalysisSettings settings)
    {
        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, "{\n}\n");
        }
        JsonFileEdit.Apply(configPath, text => [JsonFileEdit.Replace(text, "analysis", settings.ToJson())],
            tmp => AppConfig.Load(tmp).Analysis.Equals(settings), Strings.Config_NotSaved);
    }
}

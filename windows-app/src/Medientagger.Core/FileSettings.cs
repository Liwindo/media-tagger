using System.Globalization;
using System.Text.Json;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// Which files are tagged: the formats the user switched on and a size limit per kind of file.
/// config.json → files: { "formats": ["jpg", …], "maxMegabytes": { "photos": 0, "raw": 0, "videos": 100 } } (0 = no
/// limit). Missing = <see cref="Default"/>: every format but RAW, videos up to 100 MB (the fixed rule before).
/// </summary>
public sealed record FileSettings(IReadOnlySet<string> Formats, int PhotoMegabytes, int RawMegabytes, int VideoMegabytes)
{
    /// <summary>Videos up to 100 MB.</summary>
    public const int DefaultVideoMegabytes = 100;

    /// <summary>The highest limit that can be set (100 GB); 0 means no limit.</summary>
    public const int MaxMegabytes = 100_000;

    public static FileSettings Default { get; } = new(
        MediaFormats.All.Where(f => f.Group != FormatGroup.Raw).Select(f => f.Key).ToHashSet(StringComparer.Ordinal), 0, 0, DefaultVideoMegabytes);

    public bool IsOn(MediaFormat format) => Formats.Contains(format.Key);

    /// <summary>At least one format of the group is switched on.</summary>
    public bool IsOn(FormatGroup group) => MediaFormats.InGroup(group).Any(IsOn);

    public int Megabytes(SizeClass c) => c switch
    {
        SizeClass.Raw => RawMegabytes,
        SizeClass.Videos => VideoMegabytes,
        _ => PhotoMegabytes,
    };

    /// <summary>The size limit in bytes, null = no limit.</summary>
    public long? MaxBytes(SizeClass c) => Megabytes(c) is > 0 and var mb ? mb * 1024L * 1024 : null;

    public bool IsTooLarge(MediaFormat format, long size) => MaxBytes(format.SizeClass) is { } max && size > max;

    /// <summary>A file of a format that is switched on and within its size limit.</summary>
    public bool Allows(string path, long size) => MediaFormats.Of(path) is { } f && IsOn(f) && !IsTooLarge(f, size);

    /// <summary>Only formats that are switched on (the size does not matter): what the scan reads into the catalog.</summary>
    public bool Knows(string path) => MediaFormats.Of(path) is { } f && IsOn(f);

    /// <summary>The same settings with the formats of a group switched on or off.</summary>
    public FileSettings WithGroup(FormatGroup group, bool on)
    {
        var set = new HashSet<string>(Formats, StringComparer.Ordinal);
        foreach (var f in MediaFormats.InGroup(group))
        {
            _ = on ? set.Add(f.Key) : set.Remove(f.Key);
        }
        return this with { Formats = set };
    }

    /// <summary>The same settings with one format switched on or off.</summary>
    public FileSettings WithFormat(MediaFormat format, bool on)
    {
        var set = new HashSet<string>(Formats, StringComparer.Ordinal);
        _ = on ? set.Add(format.Key) : set.Remove(format.Key);
        return this with { Formats = set };
    }

    internal static FileSettings Parse(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw new ConfigException("files must be an object");
        }
        var formats = Default.Formats;
        if (e.TryGetProperty("formats", out var f))
        {
            if (f.ValueKind != JsonValueKind.Array)
            {
                throw new ConfigException("files.formats must be a list");
            }
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in f.EnumerateArray())
            {
                var key = item.ValueKind == JsonValueKind.String ? MediaFormats.ByName(item.GetString()!)?.Key : null;
                set.Add(key ?? throw new ConfigException($"files.formats: unknown format (known: {string.Join(", ", MediaFormats.All.Select(x => x.Key))})"));
            }
            if (set.Count == 0)
            {
                throw new ConfigException("files.formats must name at least one format");
            }
            formats = set;
        }
        int photos = 0, raw = 0, videos = DefaultVideoMegabytes;
        if (e.TryGetProperty("maxMegabytes", out var m))
        {
            if (m.ValueKind != JsonValueKind.Object)
            {
                throw new ConfigException("files.maxMegabytes must be an object");
            }
            photos = Megabytes(m, "photos", photos);
            raw = Megabytes(m, "raw", raw);
            videos = Megabytes(m, "videos", videos);
        }
        return new FileSettings(formats, photos, raw, videos);
    }

    private static int Megabytes(JsonElement m, string name, int fallback) =>
        !m.TryGetProperty(name, out var v) ? fallback
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n is >= 0 and <= MaxMegabytes ? n
        : throw new ConfigException($"files.maxMegabytes.{name} must be a whole number from 0 (no limit) to {MaxMegabytes.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>The value of "files" in config.json (formats in the order of <see cref="MediaFormats.All"/>).</summary>
    public string ToJson() =>
        "{ \"formats\": " + JsonFileEdit.JsonArray(MediaFormats.All.Where(IsOn).Select(f => f.Key)) +
        ", \"maxMegabytes\": { \"photos\": " + PhotoMegabytes.ToString(CultureInfo.InvariantCulture) +
        ", \"raw\": " + RawMegabytes.ToString(CultureInfo.InvariantCulture) +
        ", \"videos\": " + VideoMegabytes.ToString(CultureInfo.InvariantCulture) + " } }";

    public bool Equals(FileSettings? other) =>
        other is not null && Formats.SetEquals(other.Formats) && PhotoMegabytes == other.PhotoMegabytes
        && RawMegabytes == other.RawMegabytes && VideoMegabytes == other.VideoMegabytes;

    public override int GetHashCode() => HashCode.Combine(Formats.Count, PhotoMegabytes, RawMegabytes, VideoMegabytes);

    /// <summary>
    /// Writes the settings into config.json without touching anything else (comments, layout); the result is checked
    /// before it replaces the file. At least one format must stay on.
    /// </summary>
    public static void Save(string configPath, FileSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Formats.Count == 0)
        {
            throw new ConfigException("files.formats must name at least one format");
        }
        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, "{\n}\n");
        }
        JsonFileEdit.Apply(configPath, text => [JsonFileEdit.Replace(text, "files", settings.ToJson())],
            tmp => AppConfig.Load(tmp).Files.Equals(settings), Strings.Config_NotSaved);
    }
}

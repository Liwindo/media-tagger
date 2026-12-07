namespace Medientagger.Core;

/// <summary>How the formats are grouped for the user's choice (a tick per format, grouped).</summary>
public enum FormatGroup
{
    Photos,
    Gif,
    Videos,
    Raw,
}

/// <summary>The kinds of files that get their own size limit (photos with GIFs, RAW, videos).</summary>
public enum SizeClass
{
    Photos,
    Raw,
    Videos,
}

/// <summary>A file format the Medientagger can tag: its file extension without the dot, lower case ("jpg").</summary>
public sealed record MediaFormat(string Key, FormatGroup Group, MediaKind Kind)
{
    public SizeClass SizeClass => Group switch
    {
        FormatGroup.Raw => SizeClass.Raw,
        FormatGroup.Videos => SizeClass.Videos,
        _ => SizeClass.Photos,
    };
}

/// <summary>
/// Every format the Medientagger knows. Pictures (photos, GIFs, RAW) are read with Windows Imaging Component - RAW
/// through Microsoft's "Raw Image Extension" (DNG also without it) -, videos with Media Foundation. Which of them are
/// tagged is the user's choice (<see cref="FileSettings"/>); RAW is off unless switched on.
/// </summary>
public static class MediaFormats
{
    public static IReadOnlyList<MediaFormat> All { get; } =
    [
        .. new[] { "jpg", "jpeg", "png", "heic", "heif", "webp", "bmp", "tif", "tiff" }.Select(k => new MediaFormat(k, FormatGroup.Photos, MediaKind.Image)),
        new MediaFormat("gif", FormatGroup.Gif, MediaKind.Gif),
        .. new[] { "mp4", "mov", "m4v", "avi", "mkv", "wmv", "3gp", "mpg", "mpeg", "mts", "m2ts", "webm", "flv" }
            .Select(k => new MediaFormat(k, FormatGroup.Videos, MediaKind.Video)),
        // Sony, Canon, Nikon, Olympus, Panasonic, Fujifilm, Pentax, Samsung, Adobe/phones, Hasselblad, Phase One, Sigma,
        // Leica, Minolta, Kodak, Epson - the formats of Microsoft's Raw Image Extension (LibRaw)
        .. new[] { "arw", "sr2", "srf", "cr2", "cr3", "crw", "nef", "nrw", "orf", "rw2", "raf", "pef", "srw", "dng", "3fr", "iiq", "x3f", "rwl", "mrw", "kdc", "erf" }
            .Select(k => new MediaFormat(k, FormatGroup.Raw, MediaKind.Image)),
    ];

    private static readonly Dictionary<string, MediaFormat> ByKey = All.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Formats of a camera's own picture next to a RAW file of the same name: then only that one is tagged.</summary>
    private static readonly HashSet<string> TwinKeys = new(["jpg", "jpeg", "heic", "heif"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The format of a file name or path by its extension (any letter case), null if it is no known format.</summary>
    public static MediaFormat? Of(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length > 1 && ByKey.TryGetValue(ext[1..], out var f) ? f : null;
    }

    /// <summary>The format with this key ("jpg"), null if unknown.</summary>
    public static MediaFormat? ByName(string key) => ByKey.GetValueOrDefault(key);

    public static IEnumerable<MediaFormat> InGroup(FormatGroup group) => All.Where(f => f.Group == group);

    /// <summary>Whether a file of this name may be the camera picture of a RAW file (JPEG or HEIC).</summary>
    public static bool IsTwinFormat(string path) => Path.GetExtension(path) is { Length: > 1 } ext && TwinKeys.Contains(ext[1..]);
}

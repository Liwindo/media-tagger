using System.Windows.Media;
using System.Windows.Media.Imaging;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// A file that cannot be analysed. The message is English (stored as the skip reason and logged, like the log);
/// <see cref="Text"/> also has it in the UI language for the window.
/// </summary>
/// <param name="detail">Technical detail (an error code, the type of an exception) for the log and the catalog only - the
/// window shows <see cref="Text"/>.</param>
public sealed class ImageException(LocalText text, string? detail = null) : Exception(detail is null ? text.English : $"{text.English} ({detail})")
{
    public static ImageException Of(string key, params object?[] args) => new(LocalText.Of(key, args));

    public static ImageException WithDetail(string key, string detail, params object?[] args) => new(LocalText.Of(key, args), detail);

    public LocalText Text => text;
}

/// <summary>
/// Decodes images with Windows Imaging Component (JPEG/PNG/TIFF/BMP/GIF, HEIC via the installed HEIF extension),
/// applies EXIF orientation, downsizes and re-encodes as JPEG without any metadata (no GPS/EXIF leaves this step).
/// The original file is opened read-only and never modified.
/// </summary>
public static class ImagePreparer
{
    public const int MaxEdge = 1024;
    public const long MaxPixels = 200_000_000; // decompression-bomb guard (checked before full decode)

    public static byte[] PrepareJpeg(string path, int maxEdge = MaxEdge, long maxPixels = MaxPixels) =>
        PrepareJpeg(path, out _, out _, maxEdge, maxPixels);

    /// <summary>Same, and reports the original pixel size (to skip tiny images such as icons).</summary>
    public static byte[] PrepareJpeg(string path, out int width, out int height, int maxEdge = MaxEdge, long maxPixels = MaxPixels)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        BitmapDecoder decoder;
        try
        {
            decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.Default);
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException)
        {
            throw ImageException.WithDetail(nameof(Strings.Image_Unsupported), e.GetType().Name);
        }
        var frame = decoder.Frames[0];
        width = frame.PixelWidth;
        height = frame.PixelHeight;
        if ((long)frame.PixelWidth * frame.PixelHeight > maxPixels)
        {
            throw ImageException.Of(nameof(Strings.Image_TooLarge), frame.PixelWidth, frame.PixelHeight);
        }

        return EncodeJpeg(Orient(frame, ReadOrientation(frame)), maxEdge);
    }

    /// <summary>Downsizes to <paramref name="maxEdge"/> and encodes as JPEG without any metadata.</summary>
    public static byte[] EncodeJpeg(BitmapSource source) => EncodeJpeg(source, MaxEdge);

    public static byte[] EncodeJpeg(BitmapSource source, int maxEdge)
    {
        var img = source;
        var scale = Math.Min(1.0, (double)maxEdge / Math.Max(img.PixelWidth, img.PixelHeight));
        if (scale < 1.0)
        {
            img = new TransformedBitmap(img, new ScaleTransform(scale, scale));
        }
        if (img.Format != PixelFormats.Bgr24)
        {
            img = new FormatConvertedBitmap(img, PixelFormats.Bgr24, null, 0);
        }

        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        // no thumbnail, metadata or colour contexts: Create(img) alone would copy those of a frame that arrives unchanged
        encoder.Frames.Add(BitmapFrame.Create(img, null, null, null));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    internal static ushort ReadOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata md && md.GetQuery("System.Photo.Orientation") is ushort o && o is >= 1 and <= 8)
            {
                return o;
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            // no readable metadata - treat as upright
        }
        return 1;
    }

    /// <summary>EXIF orientation 1..8 -> upright image.</summary>
    internal static BitmapSource Orient(BitmapSource src, ushort orientation)
    {
        (double angle, bool flip) = orientation switch
        {
            2 => (0, true),
            3 => (180, false),
            4 => (180, true),
            5 => (270, true), // mirror, then 270° clockwise = transposed (stored row 0 is the visual left)
            6 => (90, false),
            7 => (90, true),  // mirror, then 90° clockwise = transversed (stored row 0 is the visual right)
            8 => (270, false),
            _ => (0, false),
        };
        if (angle == 0 && !flip)
        {
            return src;
        }
        var t = new TransformGroup();
        if (flip)
        {
            t.Children.Add(new ScaleTransform(-1, 1));
        }
        if (angle != 0)
        {
            t.Children.Add(new RotateTransform(angle));
        }
        return new TransformedBitmap(src, t);
    }
}

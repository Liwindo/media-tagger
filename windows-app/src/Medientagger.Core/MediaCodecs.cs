using System.Runtime.InteropServices;

namespace Medientagger.Core;

/// <summary>Extensions of Windows the Medientagger needs for some formats (installed from the Microsoft Store).</summary>
public enum Codec
{
    /// <summary>"HEIF Image Extensions": reads .heic/.heif (the pictures inside are HEVC: needs <see cref="Hevc"/> as well).</summary>
    Heif,

    /// <summary>"HEVC Video Extensions": HEVC videos (most phone videos) and the pictures inside HEIC files. Paid in the Store.</summary>
    Hevc,

    /// <summary>"WebP Image Extensions": reads .webp.</summary>
    Webp,

    /// <summary>"Raw Image Extension": reads camera RAW files (ARW, CR2, CR3, NEF …; DNG reads Windows itself). Only
    /// needed when the user switched RAW on.</summary>
    Raw,
}

/// <summary>Files of the selection that need an extension (see <see cref="Catalog.CountCodecFiles"/>).</summary>
public sealed record CodecFiles(int Heic, int Webp, int VideosWithoutDecoder, int Raw = 0);

/// <summary>An extension that is missing while files in the selection need it.</summary>
public sealed record CodecNeed(Codec Codec, int Files);

/// <summary>
/// Which extensions are installed and which of them the selected folders need (check, show a hint
/// only when such files are in the selection - with their number -, a button opens the Store page; without the extension
/// these files stay skipped and logged). Images: Windows Imaging Component knows a decoder for the container format
/// (also one from the Store); videos: Media Foundation has a decoder for HEVC (<c>MFTEnumEx</c>, also hardware).
/// Nothing is installed by the program itself.
/// </summary>
public static class MediaCodecs
{
    /// <summary>GUID_ContainerFormatHeif (wincodec.h).</summary>
    public static readonly Guid HeifContainer = new("E1E62521-6787-405B-A339-500715B5763F");

    /// <summary>GUID_ContainerFormatWebp (wincodec.h).</summary>
    public static readonly Guid WebpContainer = new("E094B0E2-67F2-45B3-B0EA-115337CA7CF3");

    /// <summary>GUID_ContainerFormatRaw (wincodec.h): the decoder of the "Raw Image Extension". Missing on the
    /// developer's PC before the extension (CreateDecoder → WINCODEC_ERR_COMPONENTNOTFOUND; DNG has its own
    /// built-in decoder).</summary>
    public static readonly Guid RawContainer = new("FE99CE60-F19C-433C-A3AE-00ACEFA9CA21");

    /// <summary>MFVideoFormat_HEVC (FOURCC "HEVC").</summary>
    public static readonly Guid HevcSubtype = new("43564548-0000-0010-8000-00AA00389B71");

    /// <summary>Microsoft Store product IDs (HEVC: the paid package - the free one "from Device
    /// Manufacturer" is hidden in the Store and often not offered).</summary>
    public static string StoreId(Codec codec) => codec switch
    {
        Codec.Heif => "9PMMSR1CGPWG",
        Codec.Webp => "9PG2DK419DRG",
        Codec.Raw => "9NCTDW2W1BH8", // apps.microsoft.com/detail/9nctdw2w1bh8
        _ => "9NMZLZ57R3T7",
    };

    /// <summary>Opens the product page in the Store app.</summary>
    public static Uri StoreUri(Codec codec) => new("ms-windows-store://pdp/?ProductId=" + StoreId(codec));

    public static bool IsInstalled(Codec codec) => codec switch
    {
        Codec.Heif => HasImageDecoder(HeifContainer),
        Codec.Webp => HasImageDecoder(WebpContainer),
        Codec.Raw => HasImageDecoder(RawContainer),
        _ => HasVideoDecoder(HevcSubtype),
    };

    /// <summary>
    /// The extensions that are missing for files of the selection, in the order HEIF, HEVC, WebP, RAW. HEIC pictures need HEIF
    /// and HEVC; videos skipped for want of a decoder need HEVC (the usual case; the hint counts them all).
    /// </summary>
    public static IReadOnlyList<CodecNeed> Missing(CodecFiles files, Func<Codec, bool> installed)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(installed);
        var list = new List<CodecNeed>();
        if (files.Heic > 0 && !installed(Codec.Heif))
        {
            list.Add(new CodecNeed(Codec.Heif, files.Heic));
        }
        var hevc = files.Heic + files.VideosWithoutDecoder;
        if (hevc > 0 && !installed(Codec.Hevc))
        {
            list.Add(new CodecNeed(Codec.Hevc, hevc));
        }
        if (files.Webp > 0 && !installed(Codec.Webp))
        {
            list.Add(new CodecNeed(Codec.Webp, files.Webp));
        }
        if (files.Raw > 0 && !installed(Codec.Raw))
        {
            list.Add(new CodecNeed(Codec.Raw, files.Raw));
        }
        return list;
    }

    /// <summary>Windows Imaging Component has a decoder for this container format (built in or from the Store).</summary>
    public static bool HasImageDecoder(Guid containerFormat)
    {
        var factory = (IWicImagingFactory)new WicImagingFactory();
        try
        {
            var hr = factory.CreateDecoder(containerFormat, IntPtr.Zero, out var decoder);
            if (decoder != IntPtr.Zero)
            {
                Marshal.Release(decoder);
            }
            return hr == 0;
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    /// <summary>Media Foundation has a decoder for this video format (software, from the Store, or hardware).</summary>
    public static bool HasVideoDecoder(Guid subtype)
    {
        Mf.Check(MFStartup(0x00020070, 1)); // MF_VERSION, MFSTARTUP_LITE; counted - paired with MFShutdown below
        try
        {
            var input = new MftRegisterTypeInfo { MajorType = MfVideo, SubType = subtype };
            // SYNCMFT | ASYNCMFT | HARDWARE | LOCALMFT | SORTANDFILTER: every decoder the source reader could use
            var hr = MFTEnumEx(MftCategoryVideoDecoder, 0x57, ref input, IntPtr.Zero, out var activates, out var count);
            if (hr != 0)
            {
                return false;
            }
            for (var i = 0; i < count; i++)
            {
                Marshal.Release(Marshal.ReadIntPtr(activates, i * IntPtr.Size));
            }
            Marshal.FreeCoTaskMem(activates);
            return count > 0;
        }
        finally
        {
            _ = MFShutdown();
        }
    }

    private static readonly Guid MftCategoryVideoDecoder = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    private static readonly Guid MfVideo = new("73646976-0000-0010-8000-00AA00389B71");

    [StructLayout(LayoutKind.Sequential)]
    private struct MftRegisterTypeInfo
    {
        public Guid MajorType;
        public Guid SubType;
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MFTEnumEx(Guid category, uint flags, ref MftRegisterTypeInfo input, IntPtr output, out IntPtr activates, out int count);

    [ComImport, Guid("cacaf262-9370-4615-a13b-9f5539da4c0a")]
    private class WicImagingFactory;

    /// <summary>IWICImagingFactory up to CreateDecoder (the slots before it are never called).</summary>
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWicImagingFactory
    {
        void CreateDecoderFromFilename();

        void CreateDecoderFromStream();

        void CreateDecoderFromFileHandle();

        void CreateComponentInfo();

        [PreserveSig]
        int CreateDecoder(in Guid containerFormat, IntPtr vendor, out IntPtr decoder);
    }
}

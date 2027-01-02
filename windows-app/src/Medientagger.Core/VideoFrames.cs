using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// Extracts still frames from videos with Windows Media Foundation (built into Windows, no extra software).
/// Codecs come from Windows and its Store extensions (HEVC, VP9, AV1, MPEG-2, WebM). The file is opened read-only
/// by Media Foundation; nothing is written. Every call is bounded by a timeout.
/// </summary>
public static class VideoFrames
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static readonly Lazy<bool> Started = new(() =>
    {
        Mf.Check(Mf.MFStartup(0x00020070, 1)); // MF_VERSION, MFSTARTUP_LITE (no network sockets)
        return true;
    });

    /// <summary>
    /// Returns up to <paramref name="count"/> frames spread over the video (at 10 %, 50 %, 90 % ... of the duration),
    /// upright (rotation metadata applied), frozen so they can cross threads.
    /// </summary>
    public static IReadOnlyList<BitmapSource> Extract(string path, int count = 3, TimeSpan? timeout = null)
    {
        var work = Task.Factory.StartNew(() => ExtractCore(path, count), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (!work.Wait(timeout ?? Timeout))
            {
                // Media Foundation calls cannot be aborted; the worker thread is abandoned (background thread).
                throw ImageException.Of(nameof(Strings.Video_Timeout), (timeout ?? Timeout).TotalSeconds);
            }
        }
        catch (AggregateException e) when (e.InnerException is ImageException ie)
        {
            throw ie;
        }
        catch (AggregateException e) when (e.InnerException is COMException or InvalidCastException or ArgumentException)
        {
            throw ImageException.WithDetail(nameof(Strings.Video_Unreadable), Code(e.InnerException.GetType().Name + ": ", e.InnerException.HResult));
        }
        return work.Result;
    }

    private static List<BitmapSource> ExtractCore(string path, int count)
    {
        _ = Started.Value;
        Mf.Check(Mf.MFCreateAttributes(out var attrs, 1));
        IMFSourceReader? reader = null;
        IMFAttributes? type = null;
        IMFAttributes? current = null;
        try
        {
            var enableProcessing = Mf.SourceReaderEnableVideoProcessing;
            attrs.SetUINT32(ref enableProcessing, 1); // decoder output converted to RGB32 by Windows
            var hr = Mf.MFCreateSourceReaderFromURL(Path.GetFullPath(path), attrs, out reader);
            if (hr < 0)
            {
                throw ImageException.WithDetail(nameof(Strings.Video_FormatUnsupported), Code("", hr));
            }
            reader.SetStreamSelection(Mf.AllStreams, false);
            reader.SetStreamSelection(Mf.FirstVideoStream, true);

            Mf.Check(Mf.MFCreateMediaType(out type));
            var major = Mf.MtMajorType;
            var video = Mf.MediaTypeVideo;
            var sub = Mf.MtSubtype;
            var rgb32 = Mf.VideoFormatRgb32;
            type.SetGUID(ref major, ref video);
            type.SetGUID(ref sub, ref rgb32);
            var typePtr = Mf.QueryInterface(type, Mf.IidMediaType);
            try
            {
                hr = reader.SetCurrentMediaType(Mf.FirstVideoStream, IntPtr.Zero, typePtr);
            }
            finally
            {
                Marshal.Release(typePtr);
            }
            if (hr < 0)
            {
                throw ImageException.WithDetail(nameof(Strings.Video_NoDecoder), Code("", hr));
            }

            reader.GetCurrentMediaType(Mf.FirstVideoStream, out current);
            var frameSize = Mf.MtFrameSize;
            current.GetUINT64(ref frameSize, out var packed);
            var width = (int)(packed >> 32);
            var height = (int)(packed & 0xFFFFFFFF);
            if (width <= 0 || height <= 0 || (long)width * height > ImagePreparer.MaxPixels)
            {
                throw ImageException.WithDetail(nameof(Strings.Video_Unreadable), string.Create(CultureInfo.InvariantCulture, $"invalid size {width}x{height}"));
            }
            var strideKey = Mf.MtDefaultStride;
            var stride = current.GetUINT32(ref strideKey, out var s) >= 0 ? s : width * 4;
            var rotKey = Mf.MtVideoRotation;
            var rotation = current.GetUINT32(ref rotKey, out var r) >= 0 ? r : 0;

            var duration = Duration(reader);
            var frames = new List<BitmapSource>();
            for (var i = 0; i < count; i++)
            {
                var target = duration > 0 ? (long)(duration * (0.1 + (0.8 * i / Math.Max(1, count - 1)))) : 0;
                if (count == 1)
                {
                    target = duration / 2;
                }
                var frame = ReadFrameAt(reader, target, width, height, stride);
                if (frame is not null)
                {
                    frames.Add(Rotate(frame, rotation));
                }
                if (duration <= 0)
                {
                    break; // no duration known: one frame from the start is all we can do
                }
            }
            return frames.Count > 0 ? frames : throw ImageException.Of(nameof(Strings.Video_NoFrame));
        }
        finally
        {
            Mf.ReleaseCom(current);
            Mf.ReleaseCom(type);
            Mf.ReleaseCom(reader);
            Mf.ReleaseCom(attrs);
        }
    }

    // an error code of Media Foundation for the log, written as Windows writes it
    private static string Code(string prefix, int hr) => string.Create(CultureInfo.InvariantCulture, $"{prefix}0x{hr:X8}");

    private static long Duration(IMFSourceReader reader)
    {
        var pv = Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++)
            {
                Marshal.WriteByte(pv, i, 0);
            }
            var key = Mf.PdDuration;
            if (reader.GetPresentationAttribute(Mf.MediaSource, ref key, pv) < 0)
            {
                return 0;
            }
            var value = Marshal.ReadInt64(pv, 8); // VT_UI8, 100-ns units
            Mf.Check(Mf.PropVariantClear(pv)); // VT_UI8 holds no allocation; checked anyway
            return value;
        }
        finally
        {
            Marshal.FreeHGlobal(pv);
        }
    }

    private static BitmapSource? ReadFrameAt(IMFSourceReader reader, long target, int width, int height, int stride)
    {
        var pv = Marshal.AllocHGlobal(24);
        try
        {
            for (var i = 0; i < 24; i++)
            {
                Marshal.WriteByte(pv, i, 0);
            }
            Marshal.WriteInt16(pv, 0, 20); // VT_I8
            Marshal.WriteInt64(pv, 8, target);
            var none = Guid.Empty;
            reader.SetCurrentPosition(ref none, pv);
        }
        finally
        {
            Marshal.FreeHGlobal(pv);
        }

        // Seeking lands on the key frame before the target: decode forward (bounded) until the target time.
        BitmapSource? last = null;
        for (var n = 0; n < 300; n++)
        {
            Mf.Check(reader.ReadSample(Mf.FirstVideoStream, 0, out _, out var flags, out var time, out var samplePtr));
            if (samplePtr == IntPtr.Zero)
            {
                if ((flags & 0x2) != 0)
                {
                    return last; // end of stream
                }
                continue;
            }
            var sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePtr);
            Marshal.Release(samplePtr);
            try
            {
                last = ToBitmap(sample, width, height, stride);
            }
            finally
            {
                Mf.ReleaseCom(sample);
            }
            if (time >= target)
            {
                return last;
            }
        }
        return last;
    }

    private static BitmapSource ToBitmap(IMFSample sample, int width, int height, int stride)
    {
        sample.ConvertToContiguousBuffer(out var buffer);
        try
        {
            buffer.Lock(out var data, out _, out var length);
            try
            {
                var abs = Math.Abs(stride);
                if ((long)abs * height > length || abs < width * 4)
                {
                    throw ImageException.WithDetail(nameof(Strings.Video_Unreadable), "unexpected frame format");
                }
                var pixels = new byte[abs * height];
                Marshal.Copy(data, pixels, 0, pixels.Length);
                BitmapSource bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, abs);
                if (stride < 0)
                {
                    bmp = new TransformedBitmap(bmp, new ScaleTransform(1, -1)); // bottom-up buffer
                }
                bmp.Freeze();
                return bmp;
            }
            finally
            {
                buffer.Unlock();
            }
        }
        finally
        {
            Mf.ReleaseCom(buffer);
        }
    }

    private static BitmapSource Rotate(BitmapSource src, int degrees)
    {
        if (degrees is not (90 or 180 or 270))
        {
            return src;
        }
        var rotated = new TransformedBitmap(src, new RotateTransform(degrees));
        rotated.Freeze();
        return rotated;
    }
}

// ---- Media Foundation interop (only the members used; vtable order must match mfobjects.h / mfreadwrite.h) -----

internal static class Mf
{
    public const int FirstVideoStream = unchecked((int)0xFFFFFFFC);
    public const int AllStreams = unchecked((int)0xFFFFFFFE);
    public const int MediaSource = unchecked((int)0xFFFFFFFF);

    public static readonly Guid SourceReaderEnableVideoProcessing = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    public static readonly Guid MtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid VideoFormatRgb32 = new("00000016-0000-0010-8000-00aa00389b71");
    public static readonly Guid MtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MtDefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MtVideoRotation = new("c380465d-2271-428c-9b83-ecea3b4a85c1");
    public static readonly Guid PdDuration = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    public static readonly Guid IidMediaType = new("44ae0fa8-ea31-4109-8d2e-4cae4997c555");

    // System32 only: mfplat.dll and mfreadwrite.dll are no KnownDLLs - without a fixed search path a DLL
    // of the same name in the program folder would be loaded instead
    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int MFStartup(int version, int flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int MFCreateAttributes(out IMFAttributes attributes, int initialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int MFCreateMediaType(out IMFAttributes mediaType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int MFCreateSourceReaderFromURL(string url, IMFAttributes attributes, out IMFSourceReader reader);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern int PropVariantClear(IntPtr pvar);

    public static void Check(int hr)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
    }

    public static IntPtr QueryInterface(object com, Guid iid)
    {
        var unk = Marshal.GetIUnknownForObject(com);
        try
        {
            Check(Marshal.QueryInterface(unk, in iid, out var ptr));
            return ptr;
        }
        finally
        {
            Marshal.Release(unk);
        }
    }

    public static void ReleaseCom(object? o)
    {
        if (o is not null && Marshal.IsComObject(o))
        {
            Marshal.FinalReleaseComObject(o);
        }
    }
}

[ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFAttributes
{
    void GetItem();
    void GetItemType();
    void CompareItem();
    void Compare();
    [PreserveSig] int GetUINT32(ref Guid key, out int value);
    [PreserveSig] int GetUINT64(ref Guid key, out long value);
    void GetDouble();
    void GetGUID();
    void GetStringLength();
    void GetString();
    void GetAllocatedString();
    void GetBlobSize();
    void GetBlob();
    void GetAllocatedBlob();
    void GetUnknown();
    void SetItem();
    void DeleteItem();
    void DeleteAllItems();
    void SetUINT32(ref Guid key, int value);
    void SetUINT64();
    void SetDouble();
    void SetGUID(ref Guid key, ref Guid value);
    void SetString();
    void SetBlob();
    void SetUnknown();
    void LockStore();
    void UnlockStore();
    void GetCount();
    void GetItemByIndex();
    void CopyAllItems();
}

[ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSourceReader
{
    void GetStreamSelection();
    void SetStreamSelection(int streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
    void GetNativeMediaType();
    void GetCurrentMediaType(int streamIndex, out IMFAttributes mediaType);
    [PreserveSig] int SetCurrentMediaType(int streamIndex, IntPtr reserved, IntPtr mediaType);
    void SetCurrentPosition(ref Guid timeFormat, IntPtr position);
    [PreserveSig] int ReadSample(int streamIndex, int controlFlags, out int actualStreamIndex, out int streamFlags, out long timestamp, out IntPtr sample);
    void Flush();
    void GetServiceForStream();
    [PreserveSig] int GetPresentationAttribute(int streamIndex, ref Guid key, IntPtr value);
}

[ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFSample
{
    // IMFAttributes (30 slots, not used here)
    void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09(); void A10();
    void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19(); void A20();
    void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29(); void A30();
    void GetSampleFlags();
    void SetSampleFlags();
    void GetSampleTime();
    void SetSampleTime();
    void GetSampleDuration();
    void SetSampleDuration();
    void GetBufferCount();
    void GetBufferByIndex();
    void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
}

[ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFMediaBuffer
{
    void Lock(out IntPtr buffer, out int maxLength, out int currentLength);
    void Unlock();
}

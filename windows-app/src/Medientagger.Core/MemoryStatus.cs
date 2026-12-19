using System.Runtime.InteropServices;

namespace Medientagger.Core;

/// <summary>Working memory and commit limit of this PC (GlobalMemoryStatusEx); null when Windows does not answer.</summary>
internal static class MemoryStatus
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref Status buffer);

    private static Status? Read()
    {
        var s = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        return GlobalMemoryStatusEx(ref s) ? s : null;
    }

    /// <summary>Working memory available now.</summary>
    public static long? Available() => Read() is { } s ? (long)s.AvailPhys : null;

    /// <summary>What can still be committed now: free working memory plus free room in the page files.</summary>
    public static long? CommitAvailable() => Read() is { } s ? (long)s.AvailPageFile : null;
}

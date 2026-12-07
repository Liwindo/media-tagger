using System.Runtime.InteropServices;

namespace Medientagger.Core;

/// <summary>
/// Keeps Windows from going to standby while a run is going. Only the system is kept awake, not the
/// display; a sleep the user starts himself (button, lid) still works. The request belongs to the calling thread: create
/// and dispose it on the same, long-lived thread (the UI thread).
/// </summary>
public sealed class StayAwake : IDisposable
{
    internal const uint Continuous = 0x80000000;
    internal const uint SystemRequired = 0x00000001;
    internal const uint DisplayRequired = 0x00000002;

    private bool _disposed;

    public StayAwake() => SetState(Continuous | SystemRequired);

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            SetState(Continuous); // back to normal for this thread
        }
    }

    /// <summary>Sets this thread's execution state; returns the previous one (0 = failed).</summary>
    internal static uint SetState(uint flags) => NativeMethods.SetThreadExecutionState(flags);

    private static class NativeMethods
    {
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint SetThreadExecutionState(uint esFlags);
    }
}

/// <summary>Whether someone uses the PC (for runs "im Hintergrund, wenn der PC nicht benutzt wird").</summary>
public static class UserActivity
{

    /// <summary>Time since the last keyboard or mouse input in this session (a locked screen keeps counting).</summary>
    public static TimeSpan Idle
    {
        get
        {
            var info = new NativeMethods.LastInputInfo { Size = (uint)Marshal.SizeOf<NativeMethods.LastInputInfo>() };
            if (!NativeMethods.GetLastInputInfo(ref info))
            {
                return TimeSpan.Zero; // unknown: treat as in use
            }
            var ms = unchecked((uint)Environment.TickCount - info.Time);
            return TimeSpan.FromMilliseconds(ms);
        }
    }

    /// <summary>
    /// A program keeps the display on (a video, a presentation, a game in full screen often does): the PC counts as in use
    /// even without input.
    /// </summary>
    public static bool DisplayKeptOn => (SystemState() & StayAwake.DisplayRequired) != 0;

    /// <summary>The execution state requested by all programs together (null = not readable).</summary>
    internal static uint? SystemState()
    {
        uint state = 0;
        return NativeMethods.CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, ref state, sizeof(uint)) == 0 ? state : null;
    }

    private const int SystemExecutionState = 16;

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct LastInputInfo
        {
            public uint Size;
            public uint Time;
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetLastInputInfo(ref LastInputInfo plii);

        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength,
            ref uint outputBuffer, uint outputBufferLength);
    }
}

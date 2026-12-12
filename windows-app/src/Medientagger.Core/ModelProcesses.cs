using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Medientagger.Core;

/// <summary>A process as Windows lists it: its id, the id of the process that started it, its file name.</summary>
public sealed record ProcessEntry(int Pid, int Parent, string Exe);

/// <summary>What happened to left-over model processes before a run: ended (the app's own) and left alone (others').</summary>
public sealed record LeftoverResult(IReadOnlyList<int> Ended, IReadOnlyList<int> NotOurs)
{
    public static LeftoverResult None { get; } = new([], []);
}

/// <summary>
/// Ollama's model processes (llama-server). One belongs to a running Ollama when the process that started it is a running
/// ollama.exe; otherwise it is left over (its Ollama crashed or was ended) or another program's (llama.cpp started by
/// hand) - either way its graphics memory is not the analysis's. Left-over ones started by the app's own Ollama are in the
/// app's job object and may be ended; all others are only reported.
/// </summary>
public static class ModelProcesses
{
    public const string RunnerExe = "llama-server.exe";

    public const string OllamaExe = "ollama.exe";

    /// <summary>The model processes of <paramref name="processes"/> whose starting process is not a running ollama.exe.</summary>
    public static IReadOnlySet<int> Orphans(IReadOnlyCollection<ProcessEntry> processes)
    {
        ArgumentNullException.ThrowIfNull(processes);
        var ollama = processes.Where(p => string.Equals(p.Exe, OllamaExe, StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid).ToHashSet();
        return processes.Where(p => string.Equals(p.Exe, RunnerExe, StringComparison.OrdinalIgnoreCase) && !ollama.Contains(p.Parent))
            .Select(p => p.Pid).ToHashSet();
    }

    /// <summary>
    /// Ends the left-over model processes in <paramref name="orphans"/> that are in the app's job (<paramref name="ours"/>);
    /// others are never touched. A process that ended meanwhile or cannot be ended counts as not ended.
    /// </summary>
    public static LeftoverResult EndOwn(IEnumerable<int> orphans, Func<int, bool> ours, Func<int, bool> end)
    {
        ArgumentNullException.ThrowIfNull(orphans);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(end);
        var ended = new List<int>();
        var notOurs = new List<int>();
        foreach (var pid in orphans.Order())
        {
            if (!ours(pid))
            {
                notOurs.Add(pid);
            }
            else if (end(pid))
            {
                ended.Add(pid);
            }
        }
        return new(ended, notOurs);
    }

    /// <summary>Ends one process; false when it is gone already or Windows refuses.</summary>
    public static bool Kill(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill();
            return p.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>All processes from one snapshot of Windows; empty when it cannot be taken.</summary>
    public static IReadOnlyList<ProcessEntry> Snapshot()
    {
        using var snap = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snap.IsInvalid)
        {
            return [];
        }
        var list = new List<ProcessEntry>();
        var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
        for (var ok = Process32FirstW(snap, ref entry); ok; ok = Process32NextW(snap, ref entry))
        {
            list.Add(new ProcessEntry((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
        }
        return list;
    }

    private const uint SnapProcess = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Medientagger.Core;

/// <summary>
/// A Windows job object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: every process assigned to it (and every child it starts
/// later, e.g. Ollama's model runners) is terminated by Windows when the last handle to the job closes. The handle is
/// only held by this process and not inheritable, so a crash or a hard kill of the Medientagger also ends a started
/// Ollama - nothing is left behind using the GPU.
/// </summary>
public sealed class KillOnCloseJob : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    private readonly SafeFileHandle _job;

    public KillOnCloseJob(bool killOnClose = true)
    {
        _job = CreateJobObjectW(IntPtr.Zero, null);
        if (_job.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed");
        }
        try
        {
            SetKillOnClose(killOnClose);
        }
        catch
        {
            _job.Dispose();
            throw;
        }
    }

    /// <summary>Whether closing the job ends its processes. Can be changed while processes run (user setting).</summary>
    public bool KillOnClose { get; private set; }

    public void SetKillOnClose(bool on)
    {
        var info = new JobObjectExtendedLimitInformationStruct();
        info.BasicLimitInformation.LimitFlags = on ? JobObjectLimitKillOnJobClose : 0;
        var size = Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>();
        if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref info, (uint)size))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed");
        }
        KillOnClose = on;
    }

    /// <summary>Puts a running process into the job (its later children follow automatically).</summary>
    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_job, process.SafeHandle))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed");
        }
    }

    /// <summary>Whether the process with this id is in the job; false when it is gone or cannot be opened (another user's).</summary>
    public bool Contains(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return IsProcessInJob(p.SafeHandle, _job, out var inJob) && inJob;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Closes the job handle: with <see cref="KillOnClose"/> Windows terminates every process still in the job.</summary>
    public void Dispose() => _job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationStruct
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformationStruct info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
}

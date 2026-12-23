using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Medientagger.Core;

/// <summary>
/// The names of processes by id, each read once per process: Windows gives the id of an ended process to a new one,
/// so an id with another start time is read again. A process whose start time cannot be read is read every time.
/// </summary>
internal sealed class ProcessNames(Func<int, DateTime?> startOf, Func<int, (string Process, string Name)?> read)
{
    private readonly Dictionary<int, (DateTime Start, string Process, string Name)> _known = [];

    /// <summary>The process name and the name to show; ("", "?") for a process that ended.</summary>
    public (string Process, string Name) Of(int pid)
    {
        var start = startOf(pid);
        if (start is { } s && _known.TryGetValue(pid, out var known) && known.Start == s)
        {
            return (known.Process, known.Name);
        }
        if (read(pid) is not { } found)
        {
            _known.Remove(pid);
            return ("", "?");
        }
        if (start is { } started)
        {
            _known[pid] = (started, found.Process, found.Name);
        }
        return found;
    }
}

/// <summary>Reads what else runs on the PC (<see cref="SystemSnapshot"/>); made up in tests.</summary>
public interface ISystemSignals
{
    /// <summary>
    /// One reading. <paramref name="otherModels"/>: models Ollama holds that are not the run's (from <c>/api/ps</c>).
    /// The engines' load is a rate between two readings: the first reading of a reader waits
    /// <see cref="WindowsSignals.LoadSample"/> for it.
    /// </summary>
    SystemSnapshot Read(IReadOnlyList<string> otherModels);

    /// <summary>
    /// Available working memory now, without the rest of a reading (read around a model load); null: unknown - also for
    /// readers that cannot read it on its own.
    /// </summary>
    long? RamAvailable() => null;
}

/// <summary>
/// The readings of this PC without admin rights and for every graphics card maker: the cards from DXGI (name, dedicated
/// memory in full, the LUID that ties them to the counters), Windows' counters "GPU Adapter Memory", "GPU Process Memory"
/// and "GPU Engine" through PDH with their English names (a localized Windows works too), working memory from
/// GlobalMemoryStatusEx, program names from the processes. The card is the one where Ollama's processes hold memory, else
/// the one with the most dedicated memory. Anything that cannot be read stays unknown; the analysis then runs as before.
/// One query is kept open, so the load is measured over the time since the last reading.
/// </summary>
public sealed class WindowsSignals : ISystemSignals, IDisposable
{
    /// <summary>How long the first reading waits to measure the load.</summary>
    public static readonly TimeSpan LoadSample = TimeSpan.FromSeconds(1);

    private static readonly string[] OllamaNames = ["ollama", "llama-server", "ollama app"];
    private readonly Lock _lock = new();
    private readonly ProcessNames _names = new(StartOf, ReadName);
    private Pdh.Query? _query;
    private bool _primed;

    public long? RamAvailable() => MemoryStatus.Available();

    public SystemSnapshot Read(IReadOnlyList<string> otherModels)
    {
        lock (_lock)
        {
            try
            {
                return ReadLocked(otherModels);
            }
            catch (Exception e) when (e is Win32Exception or COMException or InvalidCastException or InvalidOperationException
                or DllNotFoundException or EntryPointNotFoundException)
            {
                return SystemSnapshot.Unknown with { OtherModels = otherModels };
            }
        }
    }

    private SystemSnapshot ReadLocked(IReadOnlyList<string> otherModels)
    {
        var cards = Dxgi.Adapters();
        var ram = MemoryStatus.Available();
        var ramPrograms = ram is { } a && a < Situation.NamedRamBelow ? RamPrograms() : [];
        if (_query is null)
        {
            _query = Pdh.Query.Open([@"\GPU Adapter Memory(*)\Dedicated Usage", @"\GPU Process Memory(*)\Dedicated Usage",
                @"\GPU Process Memory(*)\Shared Usage", @"\GPU Engine(*)\Utilization Percentage"]);
        }
        if (_query is null || cards.Count == 0)
        {
            return new SystemSnapshot(cards.Count == 0 ? null : Best(cards).Info, null, [], ram, ramPrograms, otherModels);
        }
        if (!_primed)
        {
            _query.Collect();
            Thread.Sleep(LoadSample);
            _primed = true;
        }
        if (!_query.Collect())
        {
            return new SystemSnapshot(Best(cards).Info, null, [], ram, ramPrograms, otherModels);
        }
        var adapter = _query.Large(0);
        var dedicated = PerProcess(_query.Large(1));
        var shared = PerProcess(_query.Large(2));
        var engines = _query.Double(3);
        // model processes whose Ollama is gone are not Ollama's (they hold memory the analysis cannot use)
        var leftovers = dedicated.Keys.Concat(shared.Keys).Any(k => IsRunner(NameOf(k.Pid).Process))
            ? ModelProcesses.Orphans(ModelProcesses.Snapshot())
            : new HashSet<int>();
        // the card Ollama works on, else the largest one
        var ollamaPids = dedicated.Keys.Where(k => OllamaNames.Contains(NameOf(k.Pid).Process, StringComparer.OrdinalIgnoreCase) && !leftovers.Contains(k.Pid)).ToList();
        var card = cards.Where(c => ollamaPids.Any(k => k.Luid == c.Luid && dedicated[k] > 0)).DefaultIfEmpty(Best(cards)).First();
        var used = adapter.Where(kv => kv.Key.StartsWith(card.Luid, StringComparison.Ordinal)).Sum(kv => kv.Value);
        var me = Environment.ProcessId;
        var programs = dedicated.Keys.Concat(shared.Keys).Where(k => k.Luid == card.Luid).Select(k => k.Pid).Distinct()
            .Select(pid =>
            {
                var (process, name) = NameOf(pid);
                var kind = pid == me ? ProgramKind.App
                    : leftovers.Contains(pid) ? ProgramKind.Leftover
                    : OllamaNames.Contains(process, StringComparer.OrdinalIgnoreCase) ? ProgramKind.Ollama
                    : ProgramKind.Other;
                return (Name: kind == ProgramKind.Ollama ? "Ollama" : name, Kind: kind, Dedicated: dedicated.GetValueOrDefault((pid, card.Luid)),
                    Shared: shared.GetValueOrDefault((pid, card.Luid)), Load: Load(engines, pid, card.Luid));
            })
            .GroupBy(p => (p.Name, p.Kind))
            .Select(g => new GpuProgram(g.Key.Name, g.Key.Kind, g.Sum(p => p.Dedicated), g.Sum(p => p.Shared), Math.Min(1, g.Sum(p => p.Load))))
            .Where(p => p.Dedicated > 0 || p.Shared > 0 || p.Load > 0)
            .ToList();
        return new SystemSnapshot(card.Info, used, programs, ram, ramPrograms, otherModels);
    }

    private static bool IsRunner(string process) => string.Equals(process + ".exe", ModelProcesses.RunnerExe, StringComparison.OrdinalIgnoreCase);

    private static (GpuInfo Info, string Luid) Best(IReadOnlyList<(GpuInfo Info, string Luid)> cards) => cards.MaxBy(c => c.Info.DedicatedBytes);

    // "pid_1234_luid_0x00000000_0x0000D1A3_phys_0" -> (1234, "luid_0x00000000_0x0000D1A3")
    internal static Dictionary<(int Pid, string Luid), long> PerProcess(Dictionary<string, long> values)
    {
        var result = new Dictionary<(int, string), long>();
        foreach (var (instance, value) in values)
        {
            if (Instance(instance) is { } key)
            {
                result[key] = result.GetValueOrDefault(key) + value;
            }
        }
        return result;
    }

    internal static (int Pid, string Luid)? Instance(string instance)
    {
        var parts = instance.Split('_');
        return parts.Length >= 5 && parts[0] == "pid" && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && parts[2] == "luid"
            ? (pid, $"luid_{parts[3]}_{parts[4]}")
            : null;
    }

    /// <summary>
    /// A process's share of the card: per engine type ("3D", "Compute_0", "VideoDecode" …) the sum of its engines, the
    /// busiest type counts (as the task manager shows it).
    /// </summary>
    internal static double Load(Dictionary<string, double> engines, int pid, string luid)
    {
        var prefix = $"pid_{pid.ToString(CultureInfo.InvariantCulture)}_{luid}_";
        return engines.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
            .GroupBy(kv => kv.Key[(kv.Key.IndexOf("_engtype_", StringComparison.Ordinal) + 1)..])
            .Select(g => g.Sum(kv => kv.Value))
            .DefaultIfEmpty(0).Max() / 100.0;
    }

    private (string Process, string Name) NameOf(int pid) => _names.Of(pid);

    // when the process with this id started (null: ended, or not readable)
    private static DateTime? StartOf(int pid)
    {
        using var handle = Native.OpenProcess(Native.QueryLimitedInformation, false, pid);
        return !handle.IsInvalid && Native.GetProcessTimes(handle, out var created, out _, out _, out _) ? DateTime.FromFileTimeUtc(created) : null;
    }

    private static (string Process, string Name)? ReadName(int pid)
    {
        string process, name;
        try
        {
            using var p = Process.GetProcessById(pid);
            process = p.ProcessName;
            name = process;
            try
            {
                // "Google Chrome" instead of "chrome" where the program says so
                if (p.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } description)
                {
                    name = description.Trim();
                }
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // another user's or an elevated process: its process name
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null; // ended meanwhile
        }
        return (process, name);
    }

    private static class Native
    {
        public const uint QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetProcessTimes(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out long creation, out long exit, out long kernel,
            out long user);
    }

    private static List<MemoryProgram> RamPrograms()
    {
        var me = Environment.ProcessId;
        var list = new List<(string Name, long Bytes)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id != me && p.Id != 0)
                    {
                        list.Add((p.ProcessName, p.WorkingSet64));
                    }
                }
                catch (InvalidOperationException)
                {
                    // ended meanwhile
                }
            }
        }
        return [.. list.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g => new MemoryProgram(g.Key, g.Sum(x => x.Bytes)))];
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _query?.Dispose();
            _query = null;
        }
    }

    /// <summary>The hardware graphics adapters from DXGI with the LUID in the form the counters name it.</summary>
    internal static class Dxgi
    {
        private const uint SoftwareAdapter = 2;

        public static List<(GpuInfo Info, string Luid)> Adapters()
        {
            var result = new List<(GpuInfo, string)>();
            var iid = typeof(IDXGIFactory1).GUID;
            if (CreateDXGIFactory1(ref iid, out var factory) != 0)
            {
                return result;
            }
            try
            {
                for (uint i = 0; ; i++)
                {
                    if (factory.EnumAdapters1(i, out var adapter) != 0) // DXGI_ERROR_NOT_FOUND after the last one
                    {
                        break;
                    }
                    try
                    {
                        adapter.GetDesc1(out var d);
                        if ((d.Flags & SoftwareAdapter) == 0)
                        {
                            result.Add((new GpuInfo(d.Description.Trim(), (long)d.DedicatedVideoMemory),
                                string.Create(CultureInfo.InvariantCulture, $"luid_0x{d.LuidHigh:X8}_0x{d.LuidLow:X8}")));
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
            return result;
        }

        [DllImport("dxgi.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        // the vtables in their order: IDXGIObject, IDXGIFactory, IDXGIFactory1 (only EnumAdapters1 is used)
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumAdapters();
            void MakeWindowAssociation();
            void GetWindowAssociation();
            void CreateSwapChain();
            void CreateSoftwareAdapter();
            [PreserveSig]
            int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        }

        // IDXGIObject, IDXGIAdapter, IDXGIAdapter1 (only GetDesc1 is used)
        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            void SetPrivateData();
            void SetPrivateDataInterface();
            void GetPrivateData();
            void GetParent();
            void EnumOutputs();
            void GetDesc();
            void CheckInterfaceSupport();
            void GetDesc1(out AdapterDesc1 desc);
        }
    }

    /// <summary>Windows' performance counters through PDH, by their English names; values of all instances.</summary>
    internal static class Pdh
    {
        private const uint FmtLarge = 0x00000400;
        private const uint FmtDouble = 0x00000200;
        private const uint MoreData = 0x800007D2;

        public sealed class Query : IDisposable
        {
            private nint _query;
            private readonly nint[] _counters;

            private Query(nint query, nint[] counters) => (_query, _counters) = (query, counters);

            /// <summary>Null when PDH or one of the counters is not available.</summary>
            public static Query? Open(string[] englishPaths)
            {
                if (PdhOpenQueryW(null, 0, out var query) != 0)
                {
                    return null;
                }
                var counters = new nint[englishPaths.Length];
                for (var i = 0; i < englishPaths.Length; i++)
                {
                    if (PdhAddEnglishCounterW(query, englishPaths[i], 0, out counters[i]) != 0)
                    {
                        _ = PdhCloseQuery(query);
                        return null;
                    }
                }
                return new Query(query, counters);
            }

            public bool Collect() => PdhCollectQueryData(_query) == 0;

            public Dictionary<string, long> Large(int counter) => Values(_counters[counter], FmtLarge, (buffer, i) => Marshal.PtrToStructure<LargeItem>(buffer + (i * Marshal.SizeOf<LargeItem>())) is var x ? (x.Name, x.Status, x.Value) : default);

            public Dictionary<string, double> Double(int counter) => Values(_counters[counter], FmtDouble, (buffer, i) => Marshal.PtrToStructure<DoubleItem>(buffer + (i * Marshal.SizeOf<DoubleItem>())) is var x ? (x.Name, x.Status, x.Value) : default);

            private static Dictionary<string, T> Values<T>(nint counter, uint format, Func<nint, int, (nint Name, uint Status, T Value)> item)
                where T : struct, System.Numerics.INumber<T>
            {
                var result = new Dictionary<string, T>(StringComparer.Ordinal);
                uint size = 0;
                if (PdhGetFormattedCounterArrayW(counter, format, ref size, out _, 0) != MoreData || size == 0)
                {
                    return result;
                }
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (PdhGetFormattedCounterArrayW(counter, format, ref size, out var count, buffer) != 0)
                    {
                        return result;
                    }
                    for (var i = 0; i < count; i++)
                    {
                        var (name, status, value) = item(buffer, i);
                        if (status == 0 && Marshal.PtrToStringUni(name) is { } instance)
                        {
                            result[instance] = result.GetValueOrDefault(instance) + value;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
                return result;
            }

            public void Dispose()
            {
                if (_query != 0)
                {
                    _ = PdhCloseQuery(_query);
                    _query = 0;
                }
            }
        }

        // PDH_FMT_COUNTERVALUE_ITEM_W: the name pointer, then CStatus (4 bytes, padded to 8) and the 64-bit value
        [StructLayout(LayoutKind.Sequential)]
        private struct LargeItem
        {
            public nint Name;
            public uint Status;
            private readonly uint _pad;
            public long Value;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DoubleItem
        {
            public nint Name;
            public uint Status;
            private readonly uint _pad;
            public double Value;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint PdhOpenQueryW(string? source, nint user, out nint query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint PdhAddEnglishCounterW(nint query, string path, nint user, out nint counter);
        [DllImport("pdh.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint PdhCollectQueryData(nint query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint buffer);
        [DllImport("pdh.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint PdhCloseQuery(nint query);
    }
}

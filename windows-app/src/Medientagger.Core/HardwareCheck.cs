using Microsoft.Win32;

namespace Medientagger.Core;

/// <summary>A graphics adapter and its dedicated memory in bytes.</summary>
public sealed record GpuInfo(string Name, long DedicatedBytes);

/// <summary>How well the PC suits the analysis (the assistant warns, it never blocks).</summary>
public enum HardwareRating
{
    /// <summary>Both models fit into the graphics memory together (measured: about 17.5 GB).</summary>
    Suitable,

    /// <summary>At least the minimum requirement: the larger model fits alone, Ollama swaps the models - clearly slower.</summary>
    Slower,

    /// <summary>Below the minimum requirement (or no graphics card): mostly the processor - very slow.</summary>
    VerySlow,
}

/// <summary>Result of the hardware check of the setup assistant.</summary>
/// <param name="Gpu">The adapter with the most dedicated memory; null if none was found.</param>
/// <param name="FreeBytes">Free space where the models are kept; null if unknown (e.g. a network path).</param>
/// <param name="NeededBytes">Missing models (as far as their size is known) plus a margin.</param>
public sealed record HardwareReport(GpuInfo? Gpu, long RamBytes, HardwareRating Rating, long? FreeBytes, long NeededBytes)
{
    public bool EnoughSpace => FreeBytes is not { } free || free >= NeededBytes;
}

/// <summary>
/// Hardware check of the setup assistant. Measured on a 24 GB card: both models together about 17.5 GB,
/// the larger one alone about 11 GB, loading a model 3-4 s, about 11 s per file. **Minimum requirement 16 GB**
/// (rather a clear requirement than much effort for small cards): from 16 GB Ollama swaps the models
/// itself (estimated 3-4 times slower, not measured); the real time is measured by the sample run. Windows reports a
/// card slightly below its nominal size (24 GB: 23.99), hence the half-gigabyte margins.
/// </summary>
public static class HardwareCheck
{
    public const long GiB = 1L << 30;
    public const long SuitableVram = 39 * (GiB / 2);   // 19.5: a 20 GB card
    public const long MinimumVram = 31 * (GiB / 2);    // 15.5: a 16 GB card (the minimum requirement)
    public const long SlowerRam = 16 * GiB;            // swapped models are reloaded from the memory cache

    /// <summary>Kept free beyond the models (database, the system).</summary>
    public const long SpaceMargin = 2 * GiB;

    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>Download sizes of the default models (as Ollama lists them, rounded up); other models: unknown.</summary>
    private static readonly Dictionary<string, long> KnownModelBytes = new(StringComparer.Ordinal)
    {
        ["qwen3-vl:8b-instruct"] = 6_200_000_000,
        ["gemma4:12b"] = 8_000_000_000,
    };

    public static long? ModelBytes(string model) => KnownModelBytes.TryGetValue(model, out var b) ? b : null;

    public static HardwareRating Rate(long? vramBytes, long ramBytes) =>
        vramBytes >= SuitableVram ? HardwareRating.Suitable
        : vramBytes >= MinimumVram && ramBytes >= SlowerRam ? HardwareRating.Slower
        : HardwareRating.VerySlow;

    public static HardwareReport Evaluate(IEnumerable<GpuInfo> gpus, long ramBytes, long? freeBytes, IEnumerable<string> missingModels)
    {
        var gpu = gpus.OrderByDescending(g => g.DedicatedBytes).FirstOrDefault();
        var needed = missingModels.Sum(m => ModelBytes(m) ?? 0) + SpaceMargin;
        return new HardwareReport(gpu, ramBytes, Rate(gpu?.DedicatedBytes, ramBytes), freeBytes, needed);
    }

    /// <summary>This PC: graphics adapters, memory, free space where the models are kept.</summary>
    public static HardwareReport Check(string modelsDir, IEnumerable<string> missingModels) =>
        Evaluate(ReadGpus(), TotalRam(), FreeBytes(modelsDir), missingModels);

    public static long TotalRam() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>Free bytes on the drive of a folder (it need not exist yet); null if unknown (network path, no drive).</summary>
    public static long? FreeBytes(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Display adapters with their dedicated memory from the drivers' registry entries (readable without admin rights;
    /// WMI's Win32_VideoController.AdapterRAM stops at 4 GB). Entries that cannot be read are skipped.
    /// </summary>
    public static IReadOnlyList<GpuInfo> ReadGpus()
    {
        var result = new List<GpuInfo>();
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(DisplayClass);
            foreach (var name in cls?.GetSubKeyNames() ?? [])
            {
                if (name.Length != 4 || !name.All(char.IsAsciiDigit))
                {
                    continue; // "Properties", "Configuration"
                }
                try
                {
                    using var k = cls!.OpenSubKey(name);
                    if (k is not null && FromValues(k.GetValue("DriverDesc") as string, k.GetValue("HardwareInformation.qwMemorySize"),
                            k.GetValue("HardwareInformation.MemorySize")) is { } gpu)
                    {
                        result.Add(gpu);
                    }
                }
                catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                    // one unreadable driver entry: skip it
                }
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // no access to the display class: no adapters known (the check then says "very slow", never blocks)
        }
        return result;
    }

    /// <summary>One adapter from its registry values: the 64-bit size if present, else the 32-bit one (DWORD or 4 bytes); null without a size.</summary>
    public static GpuInfo? FromValues(string? name, object? qwSize, object? size)
    {
        long bytes = qwSize switch
        {
            long l => l,
            byte[] { Length: 8 } b => BitConverter.ToInt64(b),
            _ => size switch
            {
                int i => (uint)i, // REG_DWORD arrives as int
                byte[] { Length: 4 } b => BitConverter.ToUInt32(b),
                _ => 0,
            },
        };
        return bytes > 0 ? new GpuInfo(string.IsNullOrWhiteSpace(name) ? "?" : name.Trim(), bytes) : null;
    }
}

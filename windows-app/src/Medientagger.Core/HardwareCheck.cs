using Microsoft.Win32;

namespace Medientagger.Core;

/// <summary>A graphics adapter and its dedicated memory in bytes.</summary>
public sealed record GpuInfo(string Name, long DedicatedBytes);

/// <summary>How the analysis can use the PC's graphics card (the assistant warns, it never blocks).</summary>
public enum HardwareRating
{
    /// <summary>Both models fit on the card together, with room for what else runs (default models: a 24 GB card).</summary>
    Both,

    /// <summary>The larger model fits alone: the models mostly work one after the other (default models: 16 to 24 GB).</summary>
    OneAtATime,

    /// <summary>Below the minimum requirement or no card with its own memory: not tested.</summary>
    BelowMinimum,
}

/// <summary>Where the models are kept, as far as it matters for loading them.</summary>
public enum ModelsPlace
{
    Local,

    /// <summary>A network drive or share: every load reads the models over the network.</summary>
    Network,

    /// <summary>A removable drive: without it the models cannot be loaded.</summary>
    Removable,

    /// <summary>A folder of a cloud client (placeholders): the client may keep the models online only.</summary>
    Cloud,
}

/// <summary>Result of the hardware check of the setup assistant.</summary>
/// <param name="Gpu">The adapter with the most dedicated memory; null if none was found.</param>
/// <param name="FreeBytes">Free space where the models are kept; null if unknown (e.g. a network path).</param>
/// <param name="NeededBytes">Missing models (as far as their size is known) plus a margin.</param>
public sealed record HardwareReport(GpuInfo? Gpu, long RamBytes, HardwareRating Rating, long? FreeBytes, long NeededBytes)
{
    public bool EnoughSpace => FreeBytes is not { } free || free >= NeededBytes;

    /// <summary>Less working memory than a 16 GB PC: the models are loaded from the drive more often.</summary>
    public bool LowRam => RamBytes < HardwareCheck.LowRam;

    /// <summary>The smallest card the models need (<see cref="HardwareCheck.MinimumFor"/>).</summary>
    public long MinimumVram { get; init; } = HardwareCheck.MinimumVram;

    /// <summary>The default models: their times were measured; with other models only the sizes are known.</summary>
    public bool StandardModels { get; init; } = true;

    /// <summary>What can be committed now (working memory plus page files); null if unknown.</summary>
    public long? CommitAvailable { get; init; }

    /// <summary>What the loaded models take of the commit limit; null if not known (other models).</summary>
    public long? CommitNeeded { get; init; }

    /// <summary>Windows manages the size of a page file, so it grows when the commit limit is reached.</summary>
    public bool PagingManaged { get; init; } = true;

    /// <summary>The models may not get their memory: too little left to commit and no page file that Windows grows.</summary>
    public bool CommitShort => !PagingManaged && CommitAvailable is { } free && CommitNeeded is { } need && free < need;

    public ModelsPlace Place { get; init; }

    /// <summary>
    /// A run by hand asks "Analyse anyway?" first: the card is below the minimum requirement and not the one the user
    /// accepted before (<paramref name="accepted"/>, <see cref="HardwareCheck.CardKey"/>).
    /// </summary>
    public bool AsksBeforeRun(string? accepted) => Rating == HardwareRating.BelowMinimum && accepted != HardwareCheck.CardKey(Gpu);
}

/// <summary>
/// Hardware check of the setup assistant. Measured on a 24 GB card with the default models: both together about
/// 17.5 GB, the larger one alone about 11 GB; both at once about 4 s per file, one after the other (two switches per
/// file) about 15 s - about four times as long. A card from 16 GB holds the larger model alone; Ollama does not swap the
/// models itself, the run loads them one after the other. A 20 GB card holds both only while other programs take at most
/// about 1.5 GB, so it mostly works one after the other. Windows reports a card slightly below its nominal size
/// (24 GB: 23.99), and the working memory below the installed size (memory reserved by the hardware), hence the margins.
/// </summary>
public static class HardwareCheck
{
    public const long GiB = 1L << 30;
    public const long SuitableVram = 23 * GiB;         // a 24 GB card
    public const long MinimumVram = 31 * (GiB / 2);    // 15.5: a 16 GB card (the minimum requirement)
    public const long LowRam = 15 * GiB;               // below a 16 GB PC

    /// <summary>Measured with the default models: both loaded take about 21 GB of the commit limit, one about 10 GB.</summary>
    public const long CommitBoth = 21 * GiB;

    public const long CommitOne = 10 * GiB;

    /// <summary>Kept free beyond the models (database, the system).</summary>
    public const long SpaceMargin = 2 * GiB;

    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string MemoryManagement = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

    /// <summary>Download sizes of the default models (as Ollama lists them, rounded up); other models: unknown.</summary>
    private static readonly Dictionary<string, long> KnownModelBytes = new(StringComparer.Ordinal)
    {
        ["qwen3-vl:8b-instruct"] = 6_200_000_000,
        ["gemma4:12b"] = 8_000_000_000,
    };

    public static long? ModelBytes(string model) => KnownModelBytes.TryGetValue(model, out var b) ? b : null;

    /// <summary>A card as the settings keep it: name and size ("none" without a card with its own memory).</summary>
    public static string CardKey(GpuInfo? gpu) => gpu is null ? "none" : FormattableString.Invariant($"{gpu.Name}|{gpu.DedicatedBytes}");

    private static bool IsDefault(ModelNeed? need) => need is null || need == Situation.DefaultNeed;

    /// <summary>
    /// The smallest card for <paramref name="need"/>: the default models (and models of unknown size) 16 GB; other models
    /// the card that leaves room for the desktop next to the larger one (<see cref="Situation.Allowed"/> not null).
    /// </summary>
    public static long MinimumFor(ModelNeed? need) =>
        IsDefault(need) ? MinimumVram : need!.Larger + Situation.Margin + Situation.DesktopShare;

    /// <summary>
    /// The rating of a card for <paramref name="need"/> (null: sizes unknown, judged like the default models). Other
    /// models fit together when the card leaves as much next to both as a 24 GB card leaves next to the default models.
    /// </summary>
    public static HardwareRating Rate(long? vramBytes, ModelNeed? need)
    {
        if (vramBytes is not { } vram)
        {
            return HardwareRating.BelowMinimum;
        }
        var both = IsDefault(need) ? vram >= SuitableVram : vram - need!.Both >= SuitableVram - Situation.DefaultNeed.Both;
        return both ? HardwareRating.Both : vram >= MinimumFor(need) ? HardwareRating.OneAtATime : HardwareRating.BelowMinimum;
    }

    /// <summary>The report without what only this PC can tell (commit limit, page files, place of the models).</summary>
    public static HardwareReport Evaluate(IEnumerable<GpuInfo> gpus, long ramBytes, long? freeBytes, IEnumerable<string> missingModels, ModelNeed? need)
    {
        var gpu = gpus.OrderByDescending(g => g.DedicatedBytes).FirstOrDefault();
        var needed = missingModels.Sum(m => ModelBytes(m) ?? 0) + SpaceMargin;
        var rating = Rate(gpu?.DedicatedBytes, need);
        var standard = need is not null && need == Situation.DefaultNeed;
        return new HardwareReport(gpu, ramBytes, rating, freeBytes, needed)
        {
            MinimumVram = MinimumFor(need),
            StandardModels = standard,
            CommitNeeded = standard ? (rating == HardwareRating.Both ? CommitBoth : CommitOne) : null,
        };
    }

    /// <summary>This PC: graphics adapters, memory, commit limit, page files, the place and free space of the models.</summary>
    public static HardwareReport Check(string modelsDir, IEnumerable<string> missingModels, ModelNeed? need) =>
        Evaluate(ReadGpus(), TotalRam(), FreeBytes(modelsDir), missingModels, need) with
        {
            CommitAvailable = MemoryStatus.CommitAvailable(),
            PagingManaged = PagingManaged(ReadPagingFiles()),
            Place = PlaceOf(modelsDir),
        };

    public static long TotalRam() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>
    /// Whether Windows manages the size of a page file (registry value <c>PagingFiles</c>): an entry "?:\pagefile.sys"
    /// (all drives) or one without sizes or with sizes 0 0 (that drive). Custom sizes only or no page file: not managed.
    /// An unreadable value (null) counts as managed, so no hint rests on what was not read.
    /// </summary>
    public static bool PagingManaged(IReadOnlyList<string>? entries)
    {
        if (entries is null)
        {
            return true;
        }
        return entries.Select(e => e.Trim()).Where(e => e.Length > 0).Any(e =>
        {
            if (e.StartsWith("?:", StringComparison.Ordinal))
            {
                return true;
            }
            var parts = e.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 1 || parts.Skip(1).All(p => p == "0");
        });
    }

    /// <summary>The page files Windows is set to use (readable without admin rights); null if the value cannot be read.</summary>
    public static IReadOnlyList<string>? ReadPagingFiles()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(MemoryManagement);
            return k?.GetValue("PagingFiles") switch
            {
                string[] list => list,
                string one => [one],
                _ => null,
            };
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where a folder lies (it need not exist yet): a network path or drive, a removable drive, or below a folder of a
    /// cloud client (a reparse point that is no link: placeholders of the Cloud Files API). Unknown counts as local.
    /// </summary>
    public static ModelsPlace PlaceOf(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return ModelsPlace.Network;
            }
            switch (new DriveInfo(root).DriveType)
            {
                case DriveType.Network:
                    return ModelsPlace.Network;
                case DriveType.Removable:
                    return ModelsPlace.Removable;
            }
            for (var d = new DirectoryInfo(full); d is not null && d.FullName.Length > root.Length; d = d.Parent)
            {
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0 && d.LinkTarget is null)
                {
                    return ModelsPlace.Cloud;
                }
            }
            return ModelsPlace.Local;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return ModelsPlace.Local;
        }
    }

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

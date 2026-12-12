using System.Globalization;
using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>Who a program on the graphics card is, as far as the analysis is concerned.</summary>
public enum ProgramKind
{
    /// <summary>Any other program, including the desktop and the browser.</summary>
    Other,

    /// <summary>Ollama and its model processes (llama-server).</summary>
    Ollama,

    /// <summary>The Medientagger itself (its window).</summary>
    App,

    /// <summary>A model process whose Ollama is gone (<see cref="ModelProcesses"/>): not the analysis's, like <see cref="Other"/>.</summary>
    Leftover,
}

/// <summary>
/// One program with graphics memory on the card the models use: its name (the processes of one program summed),
/// dedicated and shared bytes (shared = system memory the driver put its graphics data into) and its share of the card's
/// engines (0..1; null when not measured).
/// </summary>
public sealed record GpuProgram(string Name, ProgramKind Kind, long Dedicated, long Shared, double? Load = null);

/// <summary>A program and the working memory it holds.</summary>
public sealed record MemoryProgram(string Name, long Bytes);

/// <summary>
/// What the app read about the PC at one moment. <see cref="CardUsed"/> is the dedicated memory in use on
/// <see cref="Card"/> by everything (programs, the desktop, the driver); null when the counters could not be read.
/// <see cref="OtherModels"/>: models Ollama holds that are not the ones of the run.
/// </summary>
public sealed record SystemSnapshot(
    GpuInfo? Card,
    long? CardUsed,
    IReadOnlyList<GpuProgram> Programs,
    long? RamAvailable,
    IReadOnlyList<MemoryProgram> RamPrograms,
    IReadOnlyList<string> OtherModels)
{
    /// <summary>Nothing could be read: the analysis runs as if there were no other programs.</summary>
    public static SystemSnapshot Unknown { get; } = new(null, null, [], null, [], []);
}

/// <summary>Graphics memory the models of a run need: both loaded together, and the larger one alone.</summary>
public sealed record ModelNeed(long Both, long Larger);

/// <summary>Why the analysis waits.</summary>
public enum HoldCause
{
    None,

    /// <summary>Other programs hold so much graphics memory that the models no longer fit next to them.</summary>
    GraphicsMemory,

    /// <summary>Other programs keep the graphics card busy.</summary>
    GraphicsLoad,

    /// <summary>Working memory is almost full.</summary>
    Memory,
}

/// <summary>
/// The verdict on a <see cref="SystemSnapshot"/>: go, or wait and why. <see cref="Foreign"/> is the graphics memory counted
/// for other programs, <see cref="Allowed"/> how much they may hold next to the models (null: no limit - the card is too
/// small even for one model, so waiting would never end). <see cref="Text"/> says what holds the analysis, with the
/// largest causes by name; <see cref="Help"/> when it goes on and what makes it go on (one paragraph per line).
/// </summary>
public sealed record Assessment(HoldCause Cause, long Foreign, long? Allowed, LocalText Text, LocalText? Help = null)
{
    public bool Go => Cause == HoldCause.None;

    public static Assessment Clear(long foreign = 0, long? allowed = null) => new(HoldCause.None, foreign, allowed, LocalText.Raw(""));
}

/// <summary>
/// Whether the models can work next to what else runs on the PC. Other programs come first: their graphics memory counts
/// in full, so the analysis never pushes them out (the driver would move graphics data into working memory - for both, and
/// everything slows down to time-outs). Rules, in this order:
/// <list type="bullet">
/// <item>Graphics memory: other programs (the desktop and the browser included) may hold the card minus what the models
/// need minus a margin - both models if the card has room for both, else the larger one; a card too small for one model
/// has no limit.</item>
/// <item>Load: other programs together keep the card's engines busy half the time or more.</item>
/// <item>Working memory: less than <see cref="MinRamAvailable"/> available.</item>
/// </list>
/// While a run works, Windows moves graphics data of other programs into shared memory when the card is full, so their
/// dedicated memory shrinks although they still need it: their growth in shared memory since the run started counts too.
/// </summary>
public static class Situation
{
    public const long GiB = HardwareCheck.GiB;

    /// <summary>Kept free next to the models and the other programs (what the driver and the desktop take now and then).</summary>
    public const long Margin = GiB;

    /// <summary>Below this much available working memory Windows starts paging out.</summary>
    public const long MinRamAvailable = 2 * GiB;

    /// <summary>The share of the card's engines other programs may use together.</summary>
    public const double MaxOtherLoad = 0.5;

    /// <summary>How many programs a text names.</summary>
    public const int Named = 2;

    /// <summary>Longest program name in a text (the description a program gives itself can be long).</summary>
    public const int MaxName = 28;

    /// <summary>
    /// Measured with the default models at a context of 8192 on a 24 GB card: both together about 17.5 GB, the larger one
    /// alone about 11 GB (dedicated plus the shared part of its process).
    /// </summary>
    public static ModelNeed DefaultNeed { get; } = new(35 * (GiB / 2), 11 * GiB);

    /// <summary>
    /// The need of two models from their download sizes when they were not measured: each needs its weights plus about
    /// 2 GB for the context and the computation. Null when a size is unknown.
    /// </summary>
    public static ModelNeed? NeedOf(string proposeModel, string verifyModel)
    {
        if (new OllamaSettings("", proposeModel, verifyModel).UsesStandardModels)
        {
            return DefaultNeed;
        }
        if (HardwareCheck.ModelBytes(proposeModel) is not { } a || HardwareCheck.ModelBytes(verifyModel) is not { } b)
        {
            return null;
        }
        var (x, y) = (a + 2 * GiB, b + 2 * GiB);
        return new ModelNeed(x + y, Math.Max(x, y));
    }

    /// <summary>
    /// The verdict. <paramref name="need"/> null: the models' need is unknown, so graphics memory holds nothing.
    /// <paramref name="otherSharedAtStart"/>: the shared memory of other programs when the run started (null before a
    /// run). <paramref name="modelsLoaded"/>: the models of the run are loaded (with other models in Ollama, what Ollama
    /// holds beyond the run's need is counted as foreign).
    /// </summary>
    public static Assessment Assess(SystemSnapshot s, ModelNeed? need, long? otherSharedAtStart = null, bool modelsLoaded = false)
    {
        ArgumentNullException.ThrowIfNull(s);
        var others = s.Programs.Where(IsOther).ToList();
        var foreign = 0L;
        long? allowed = null;
        if (s.Card is { } card && s.CardUsed is { } used)
        {
            var own = s.Programs.Where(p => !IsOther(p)).Sum(p => p.Dedicated);
            var ollama = s.Programs.Where(p => p.Kind == ProgramKind.Ollama).Sum(p => p.Dedicated);
            // models of another tool loaded in Ollama: what Ollama holds beyond the run's own need is theirs
            var otherModels = s.OtherModels.Count > 0 ? Math.Max(0, ollama - (modelsLoaded && need is { } n ? n.Both : 0)) : 0;
            var grown = otherSharedAtStart is { } start ? Math.Max(0, others.Sum(p => p.Shared) - start) : 0;
            foreign = Math.Max(0, used - own) + otherModels + grown;
            allowed = need is null ? null : Allowed(card.DedicatedBytes, need);
            if (allowed is { } limit && foreign > limit)
            {
                var named = others.Select(p => (Name: NameOf(p), Bytes: p.Dedicated + p.Shared))
                    .Concat(otherModels > 0 ? s.OtherModels.Select(m => (Name: (string?)$"Ollama ({m})", Bytes: otherModels / s.OtherModels.Count)) : [])
                    .OrderByDescending(p => p.Bytes).Take(Named).ToList();
                var (f, c) = (Gb(foreign), Gb(card.DedicatedBytes));
                var help = named.Exists(p => p.Name is null)
                    ? Paragraphs(nameof(Strings.Situation_GraphicsMemoryHelp), nameof(Strings.Situation_LeftoverHelp))
                    : LocalText.Of(nameof(Strings.Situation_GraphicsMemoryHelp));
                return new(HoldCause.GraphicsMemory, foreign, allowed,
                    Text(nameof(Strings.Situation_GraphicsMemory), english => [f, c, Programs(named, english)]), help);
            }
        }
        if (others.Sum(p => p.Load ?? 0) >= MaxOtherLoad)
        {
            var busiest = others.Where(p => p.Load > 0).OrderByDescending(p => p.Load).Take(Named).Select(NameOf).ToList();
            return new(HoldCause.GraphicsLoad, foreign, allowed,
                Text(nameof(Strings.Situation_GraphicsLoad), english => [string.Join(", ", busiest.Select(n => Label(n, english)))]),
                LocalText.Of(nameof(Strings.Situation_GraphicsLoadHelp)));
        }
        if (s.RamAvailable is { } free && free < MinRamAvailable)
        {
            var named = s.RamPrograms.OrderByDescending(p => p.Bytes).Take(Named).Select(p => (Name: (string?)p.Name, p.Bytes)).ToList();
            var g = Gb(free);
            return new(HoldCause.Memory, foreign, allowed, Text(nameof(Strings.Situation_Memory), english => [g, Programs(named, english)]),
                LocalText.Of(nameof(Strings.Situation_MemoryHelp)));
        }
        return Assessment.Clear(foreign, allowed);
    }

    /// <summary>
    /// How much graphics memory other programs may hold next to the models: for both models if the card has room for
    /// them, else for the larger one; null when the card is too small even for that (waiting would never end).
    /// </summary>
    public static long? Allowed(long card, ModelNeed need)
    {
        ArgumentNullException.ThrowIfNull(need);
        return card >= need.Both + Margin ? card - need.Both - Margin
            : card >= need.Larger + Margin ? card - need.Larger - Margin
            : null;
    }

    /// <summary>
    /// The models Ollama holds (<paramref name="loaded"/>, from <c>/api/ps</c>) that are not the run's: a name without a
    /// tag is the same model as the name with ":latest".
    /// </summary>
    public static IReadOnlyList<string> OtherModels(IEnumerable<string> loaded, params string[] own)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        static string Full(string model) => model.Contains(':', StringComparison.Ordinal) ? model : model + ":latest";
        var mine = own.Select(Full).ToHashSet(StringComparer.Ordinal);
        return [.. loaded.Where(m => !mine.Contains(Full(m))).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The shared memory of other programs - remembered when a run starts.</summary>
    public static long OtherShared(SystemSnapshot s) => s?.Programs.Where(IsOther).Sum(p => p.Shared) ?? 0;

    private static bool IsOther(GpuProgram p) => p.Kind is ProgramKind.Other or ProgramKind.Leftover;

    // a left-over model process has no name of its own the user would know: null stands for a description of it
    private static string? NameOf(GpuProgram p) => p.Kind == ProgramKind.Leftover ? null : p.Name;

    private static string Label(string? name, bool english) =>
        name is null ? (english ? L10n.InEnglish(nameof(Strings.Situation_Leftover)) : L10n.Text(nameof(Strings.Situation_Leftover)))
        : name.Length > MaxName ? name[..(MaxName - 1)].TrimEnd() + "…"
        : name;

    /// <summary>One line for the log: the card, what is in use by whom, the largest other programs, working memory.</summary>
    public static string Describe(SystemSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Card is not { } card)
        {
            return "graphics card unknown" + Ram(s);
        }
        if (s.CardUsed is not { } used)
        {
            return $"{card.Name} {Gb(card.DedicatedBytes):0.0} GB, graphics memory counters not readable" + Ram(s);
        }
        var by = (ProgramKind k) => s.Programs.Where(p => p.Kind == k).Sum(p => p.Dedicated);
        var others = s.Programs.Where(IsOther).OrderByDescending(p => p.Dedicated + p.Shared).Take(3)
            .Select(p => FormattableString.Invariant($"{p.Name}{(p.Kind == ProgramKind.Leftover ? " (left over)" : "")} {Gb(p.Dedicated):0.0}+{Gb(p.Shared):0.0}"));
        return FormattableString.Invariant(
            $"{card.Name} {Gb(card.DedicatedBytes):0.0} GB: {Gb(used):0.0} GB in use, Ollama {Gb(by(ProgramKind.Ollama)):0.0}, app {Gb(by(ProgramKind.App)):0.0}")
            + (others.Any() ? " - others (dedicated+shared GB): " + string.Join(", ", others) : "")
            + (s.OtherModels.Count > 0 ? " - other models in Ollama: " + string.Join(", ", s.OtherModels) : "")
            + Ram(s);
    }

    private static string Ram(SystemSnapshot s) => s.RamAvailable is { } free ? FormattableString.Invariant($"; RAM {Gb(free):0.0} GB available") : "";

    private static double Gb(long bytes) => Math.Round(bytes / (double)GiB, 1);

    // "<name> <n.n> GB, <name> <n.n> GB" in the number format of the Windows region setting (CurrentCulture, which the
    // app leaves as Windows sets it); in English with a decimal point for the log
    private static string Programs(IEnumerable<(string? Name, long Bytes)> programs, bool english) =>
        string.Join(", ", programs.Select(p => string.Format(english ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture, "{0} {1:0.0} GB",
            Label(p.Name, english), Gb(p.Bytes))));

    private static LocalText Text(string key, Func<bool, object[]> args) => new(L10n.Text(key, args(false)), L10n.InEnglish(key, args(true)));

    // texts as paragraphs of their own on screen, in one line for the log
    private static LocalText Paragraphs(params string[] keys) =>
        new(string.Join("\n", keys.Select(k => L10n.Text(k))), string.Join(" ", keys.Select(k => L10n.InEnglish(k))));
}

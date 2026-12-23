using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>What a problem report says about this PC and its settings - facts the app knows, never text from the log.</summary>
public sealed record ProblemFacts
{
    /// <summary>The version of the app and its edition, e.g. "0.6.2 (public)".</summary>
    public required string AppVersion { get; init; }

    /// <summary>The Windows version, e.g. "10.0.26300".</summary>
    public required string Windows { get; init; }

    public IReadOnlyList<GpuInfo> Gpus { get; init; } = [];

    public long RamBytes { get; init; }

    /// <summary>The version the answering Ollama reports; null: none answered.</summary>
    public string? OllamaVersion { get; init; }

    /// <summary>How the app found Ollama at its start and whether it keeps it bound, e.g. "started by the app, bound".</summary>
    public string OllamaStart { get; init; } = "unknown";

    /// <summary>The configured models (propose, verify).</summary>
    public IReadOnlyList<string> Models { get; init; } = [];

    /// <summary>Ollama's digest per configured model (as kept in settings.json); a model without one shows "unknown".</summary>
    public IReadOnlyDictionary<string, string> Digests { get; init; } = new Dictionary<string, string>();

    /// <summary>The settings that change how files are analysed, e.g. "strictness Normal".</summary>
    public IReadOnlyList<string> Settings { get; init; } = [];
}

/// <summary>
/// The report a user pastes into a problem report on GitHub: the facts of <see cref="ProblemFacts"/> and, from the log,
/// only lines of a fixed format the app writes itself (end of a run, models, load and answer times) plus counts of
/// warnings and errors and the names of the exception types. Free text of the log - paths, file and folder names, tags,
/// descriptions, text read from images, server addresses - never goes in. As a second line of defence every value is
/// cleaned: addresses, Windows and Unix paths and the given private words - the names of the user, the computer, the
/// server, the account and the folders - are replaced. English, like the log.
/// </summary>
public static partial class ProblemReport
{
    /// <summary>The issue form of the Windows app in the public repository (.github/ISSUE_TEMPLATE).</summary>
    public const string Template = "windows-app.yml";

    /// <summary>How many log entries (newest first) are read for a report.</summary>
    public const int LogEntries = 20_000;

    /// <summary>How far back warnings and errors are counted.</summary>
    public static readonly TimeSpan CountedDays = TimeSpan.FromDays(7);

    private const int MaxRuns = 5;
    private const int MaxAnswers = 3;
    private const int MaxOllamaMessages = 3;
    private const int MaxOllamaMessageLength = 160;
    private const string Private = "<private>";
    private const string APath = "<path>";
    private const string AnAddress = "<address>";

    /// <summary>The graphics cards as one line: "NVIDIA GeForce RTX 4090, 24 GB"; "unknown" without any.</summary>
    public static string Gpu(IReadOnlyList<GpuInfo> gpus) =>
        gpus.Count == 0 ? "unknown" : string.Join("; ", gpus.Select(g => $"{g.Name}, {Gigabytes(g.DedicatedBytes)}"));

    /// <summary>
    /// The query of the form's address: the template and the four short fields the form has (app version, Windows,
    /// graphics card, Ollama) - nothing else, each value cleaned. GitHub sees it as soon as the browser opens it.
    /// </summary>
    public static string FormQuery(ProblemFacts facts, IEnumerable<string> privateWords)
    {
        var words = Words(privateWords);
        string Field(string id, string value) => id + "=" + Uri.EscapeDataString(Clean(value, words));
        return string.Join("&",
            "template=" + Template,
            Field("app-version", facts.AppVersion),
            Field("windows", facts.Windows),
            Field("gpu", Gpu(facts.Gpus)),
            Field("ollama", facts.OllamaVersion ?? "not answering"));
    }

    /// <summary>The whole report; <paramref name="log"/> newest first (<see cref="AppLog.ReadRecent"/>).</summary>
    public static string Text(ProblemFacts facts, IEnumerable<LogEntry> log, IEnumerable<string> privateWords, DateTimeOffset now)
    {
        var words = Words(privateWords);
        var entries = log.ToList();
        var known = KnownStopReasons();
        var b = new StringBuilder();
        b.AppendLine("Media Tagger problem report");
        b.AppendLine(CultureInfo.InvariantCulture, $"App: {facts.AppVersion}");
        b.AppendLine(CultureInfo.InvariantCulture, $"Windows: {facts.Windows}");
        b.AppendLine(CultureInfo.InvariantCulture, $"Graphics card: {Gpu(facts.Gpus)}");
        b.AppendLine(CultureInfo.InvariantCulture, $"Memory: {Gigabytes(facts.RamBytes)}");
        b.AppendLine(CultureInfo.InvariantCulture, $"Ollama: {facts.OllamaVersion ?? "not answering"} ({facts.OllamaStart})");
        b.AppendLine(CultureInfo.InvariantCulture, $"Models: {(facts.Models.Count == 0 ? "none configured" : string.Join(", ", facts.Models.Select(m => $"{m} ({Digest(facts, m)})")))}");
        b.AppendLine(CultureInfo.InvariantCulture, $"Settings: {(facts.Settings.Count == 0 ? "none" : string.Join("; ", facts.Settings))}");

        b.AppendLine();
        b.AppendLine("Last runs (newest first):");
        var runs = entries.Select(e => (e, m: RunLine().Match(e.Message))).Where(x => x.m.Success).Take(MaxRuns).ToList();
        if (runs.Count == 0)
        {
            b.AppendLine("- none in the log");
        }
        foreach (var (e, m) in runs)
        {
            var reason = m.Groups["reason"].Success ? " - " + (known.Contains(m.Groups["reason"].Value) ? m.Groups["reason"].Value : "(another reason)") : "";
            b.AppendLine(CultureInfo.InvariantCulture, $"- {Time(e)} {m.Groups["head"].Value}{reason}");
        }
        AppendLatest(b, entries, ModelsLine(), "Models of the last run", 1);
        AppendLatest(b, entries, LoadedLine(), "Last load", 1);
        AppendLatest(b, entries, AnswersLine(), "Answer times (newest first)", MaxAnswers);

        b.AppendLine();
        b.AppendLine(CultureInfo.InvariantCulture, $"Warnings and errors in the last {CountedDays.TotalDays:0} days:");
        var counted = entries.Where(e => e.Level >= LogLevel.Warning && now - e.Time <= CountedDays).ToList();
        if (counted.Count == 0)
        {
            b.AppendLine("- none");
        }
        foreach (var area in counted.GroupBy(e => e.Area).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var errors = area.Count(e => e.Level == LogLevel.Error);
            b.AppendLine(CultureInfo.InvariantCulture, $"- {Clean(area.Key, words)}: {errors} error(s), {area.Count() - errors} warning(s)");
        }
        var types = counted.SelectMany(e => ExceptionType().Matches(e.Message).Select(m => m.Groups["type"].Value.Split('.')[^1]))
            .GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} x{g.Count()}").ToList();
        if (types.Count > 0)
        {
            b.AppendLine(CultureInfo.InvariantCulture, $"- Exception types: {string.Join(", ", types)}");
        }
        // "<model>: HTTP 500 – <Ollama's message>" (OllamaClient.ServerError), only for the configured models: other
        // lines with "HTTP 500" (uploads) name files
        var http = facts.Models.Count == 0 ? [] : counted.SelectMany(e => OllamaError(facts.Models).Matches(e.Message)).ToList();
        if (http.Count > 0)
        {
            b.AppendLine("- Ollama errors: " + string.Join(", ", http.GroupBy(m => $"{m.Groups["model"].Value} HTTP {m.Groups["status"].Value}")
                .OrderByDescending(g => g.Count()).Select(g => $"{g.Key} x{g.Count()}")));
            // the same message also comes with the rest of the app's own line after it: keep the shortest of such
            var messages = http.Where(m => m.Groups["message"].Success).Select(m => m.Groups["message"].Value.Trim()).Distinct(StringComparer.Ordinal).ToList();
            messages = [.. messages.Where(m => !messages.Any(o => o.Length < m.Length && m.StartsWith(o, StringComparison.Ordinal)))
                .Take(MaxOllamaMessages).Select(Shorten)];
            foreach (var message in messages)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"  Ollama said: {message}");
            }
        }
        return Clean(b.ToString(), words);
    }

    /// <summary>
    /// Replaces addresses, Windows paths (drive and network), Unix paths of two or more parts and every private word
    /// (whole words, case ignored) - the second line of defence behind the fixed formats.
    /// </summary>
    public static string Clean(string text, IEnumerable<string> privateWords)
    {
        var cleaned = Address().Replace(text, AnAddress);
        cleaned = WindowsPath().Replace(cleaned, APath);
        cleaned = UnixPath().Replace(cleaned, APath);
        foreach (var word in Words(privateWords))
        {
            cleaned = Regex.Replace(cleaned, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", Private,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        return cleaned;
    }

    // the private words worth replacing: trimmed, at least three characters, longest first (a word inside another)
    private static List<string> Words(IEnumerable<string> words) =>
        [.. words.Select(w => w.Trim()).Where(w => w.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(w => w.Length)];

    private static void AppendLatest(StringBuilder b, List<LogEntry> entries, Regex format, string title, int max)
    {
        var lines = entries.Where(e => format.IsMatch(e.Message)).Take(max).ToList();
        if (lines.Count > 0)
        {
            b.AppendLine(CultureInfo.InvariantCulture, $"{title}:");
            foreach (var e in lines)
            {
                b.AppendLine(CultureInfo.InvariantCulture, $"- {Time(e)} {e.Message}");
            }
        }
    }

    // the stop reasons of AnalysisRunner in English: a run line keeps its reason only if it is one of these
    private static HashSet<string> KnownStopReasons() =>
    [
        AnalysisRunner.StopReason.OllamaGone().English,
        AnalysisRunner.StopReason.TooSlow().English,
        AnalysisRunner.StopReason.LoadTooSlow().English,
        AnalysisRunner.StopReason.OllamaError().English,
        AnalysisRunner.StopReason.Context().English,
        AnalysisRunner.StopReason.Systemic().English,
    ];

    private static string Digest(ProblemFacts facts, string model) =>
        facts.Digests.TryGetValue(model, out var d) && d.Length >= 12 ? d[..12] : "unknown";

    // the message ends at the end of its line or where AnalysisRunner appends the file (" at /…", " at <drive>:\…", " at
    // \\share…"): names in a path may hold spaces, so nothing after that point is kept
    private static Regex OllamaError(IReadOnlyList<string> models) =>
        new($@"(?<![\w.:\-])(?<model>{string.Join("|", models.Select(Regex.Escape))}): HTTP (?<status>\d{{3}})(?: – (?<message>[^\r\n]+?)(?= at (?:/|[A-Za-z]:[\\/]|\\\\)|\r?\n|$))?",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static string Time(LogEntry e) => e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Gigabytes(long bytes) => bytes <= 0 ? "unknown" : string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)HardwareCheck.GiB:0.#} GB");

    private static string Shorten(string s) => s.Length <= MaxOllamaMessageLength ? s : s[..MaxOllamaMessageLength] + " …";

    // AnalysisRunner: "Run finished: 5 analysed, 4 described, 0 skipped, 1 errors, 00:03:12 - <reason>"
    [GeneratedRegex(@"^(?<head>Run (?:finished|cancelled|stopped \(error\)): \d+ analysed, (?:\d+ described, )?\d+ skipped, \d+ errors, \d{2}:\d{2}:\d{2})(?: - (?<reason>.+))?$")]
    private static partial Regex RunLine();

    // RunController (ModelIdentity.Describe): "Models: qwen3-vl:8b-instruct (0123456789ab), gemma4:12b (?) - pipeline p3-v3"
    [GeneratedRegex(@"^Models: [\w.:\-]+ \((?:[0-9a-f]{12}|\?)\)(?:, [\w.:\-]+ \((?:[0-9a-f]{12}|\?)\))* - pipeline [\w.\-]+$")]
    private static partial Regex ModelsLine();

    // AnalysisRunner: "Models loaded: qwen3-vl:8b-instruct 5.0 s, gemma4:12b 3.1 s"
    [GeneratedRegex(@"^Models loaded: [\w.:\-]+ \d+\.\d s(?:, [\w.:\-]+ \d+\.\d s)*$")]
    private static partial Regex LoadedLine();

    // OllamaStats: "Ollama answers: gemma4:12b json n=3 median 2.0 s max 3.1 s; loads: …; longest request 1234 of 8192 tokens"
    [GeneratedRegex(@"^Ollama answers: [\w.:\-;=,() ]+$")]
    private static partial Regex AnswersLine();

    // an exception in a log entry: at the start of a line (Exception.ToString) or as an inner exception
    [GeneratedRegex(@"(?:^|---> )(?<type>[A-Za-z_][\w.]*Exception)(?=:|\r?$)", RegexOptions.Multiline)]
    private static partial Regex ExceptionType();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    // a drive letter with a colon and a backslash or slash, or a share path starting with two backslashes: names may hold
    // spaces, so up to a character Windows forbids in names (: " < > | ? *)
    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|\\\\)[^\r\n:""<>|?*]*")]
    private static partial Regex WindowsPath();

    // /a/b… or //host/a… (two or more parts), not inside a word or number such as 3/4: names may hold spaces, also the
    // first one, so up to the end of the line, a quote, an angle bracket or a bar
    [GeneratedRegex(@"(?<![\w./])//?[^\r\n/""'<>|]+/[^\r\n""'<>|]*")]
    private static partial Regex UnixPath();
}

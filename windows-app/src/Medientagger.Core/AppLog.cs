using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Area, string Message);

/// <summary>
/// Local log: one file per day (<c>medientagger-yyyy-MM-dd.log</c>) in "logs" of the local data folder, never synced.
/// One entry per line, tab-separated (time, level, area, message); line breaks and control characters inside the
/// message are escaped, so a hostile file name cannot forge entries. Tokens are redacted before anything is written.
/// Writing never throws: a failing log must not break the program. Files older than <see cref="RetentionDays"/> are
/// removed by <see cref="Cleanup"/>; a day's file stops growing at <see cref="MaxFileBytes"/>.
/// </summary>
public sealed partial class AppLog
{
    public const int RetentionDays = 30;
    public const long MaxFileBytes = 20L * 1024 * 1024;
    public const int MaxMessageLength = 8000;
    public const string Redacted = "[token removed]";

    private const string Prefix = "medientagger-";
    private const string Extension = ".log";
    private const string DateFormat = "yyyy-MM-dd";
    private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss.fffzzz";

    private readonly Func<DateTimeOffset> _clock;
    /// <summary>How long a line waits for another writer to free the file before it is dropped.</summary>
    private static readonly TimeSpan WriteWait = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private string? _cappedFile;

    /// <summary>The last line was not written (e.g. a program keeps the file open): the next ones try once, without waiting.</summary>
    private bool _held;

    public AppLog(string directory, Func<DateTimeOffset>? clock = null)
    {
        Directory = Path.GetFullPath(directory);
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public string Directory { get; }

    public void Info(string area, string message) => Write(LogLevel.Info, area, message);

    public void Warn(string area, string message, Exception? ex = null) => Write(LogLevel.Warning, area, message, ex);

    public void Error(string area, string message, Exception? ex = null) => Write(LogLevel.Error, area, message, ex);

    public void Write(LogLevel level, string area, string message, Exception? ex = null)
    {
        var now = _clock();
        var text = ex is null ? message : $"{message}\n{ex}";
        if (text.Length > MaxMessageLength)
        {
            text = text[..MaxMessageLength] + " …(shortened)";
        }
        var line = string.Join('\t',
            now.ToString(TimeFormat, CultureInfo.InvariantCulture),
            LevelName(level),
            Escape(Redact(area)),
            Escape(Redact(text))) + "\n";

        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                var file = FileFor(now);
                var info = new FileInfo(file);
                if (info.Exists && info.Length >= MaxFileBytes)
                {
                    if (_cappedFile == file)
                    {
                        return;
                    }
                    _cappedFile = file;
                    line = string.Join('\t', now.ToString(TimeFormat, CultureInfo.InvariantCulture), LevelName(LogLevel.Warning), "Log",
                        $"Daily limit of {MaxFileBytes / (1024 * 1024)} MB reached - further entries today are dropped.") + "\n";
                }
                AppendExclusive(file, Encoding.UTF8.GetBytes(line), wait: !_held);
                _held = false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Nowhere to report this; logging must never break the program. The next lines do not wait again.
                _held = true;
            }
        }
        if (level >= LogLevel.Warning)
        {
            ProblemWritten?.Invoke(now);
        }
    }

    /// <summary>
    /// A warning or an error was written (its time). Raised on the writing thread, which may be any thread.
    /// </summary>
    public event Action<DateTimeOffset>? ProblemWritten;

    /// <summary>
    /// The log holds a warning or an error later than <paramref name="since"/> (null: any). Reads only the files of the
    /// days since then.
    /// </summary>
    public bool HasProblemSince(DateTimeOffset? since)
    {
        var firstDay = since is { } s ? s.ToLocalTime().Date.AddDays(-1) : DateTime.MinValue; // a day more: other offsets
        foreach (var file in LogFiles().Where(f => f.Date >= firstDay).OrderByDescending(f => f.Date).Select(f => f.Path))
        {
            foreach (var line in ReadLines(file))
            {
                if (TryParse(line, out var entry) && entry.Level >= LogLevel.Warning && (since is null || entry.Time > since))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string[] ReadLines(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Newest entries first, at most <paramref name="max"/>, at least <paramref name="minLevel"/>.</summary>
    public IReadOnlyList<LogEntry> ReadRecent(int max, LogLevel minLevel = LogLevel.Info)
    {
        var result = new List<LogEntry>();
        foreach (var file in LogFiles().OrderByDescending(f => f.Date).Select(f => f.Path))
        {
            string[] lines;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                if (TryParse(lines[i], out var entry) && entry.Level >= minLevel)
                {
                    result.Add(entry);
                    if (result.Count >= max)
                    {
                        return result;
                    }
                }
            }
        }
        return result;
    }

    /// <summary>Deletes log files older than <see cref="RetentionDays"/>; returns how many were removed.</summary>
    public int Cleanup()
    {
        var oldest = _clock().Date.AddDays(-RetentionDays);
        var removed = 0;
        foreach (var (path, date) in LogFiles())
        {
            if (date < oldest)
            {
                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // try again next start
                }
            }
        }
        return removed;
    }

    /// <summary>Removes anything that looks like an API token (its prefix and at least 20 characters, so truncated ones too).</summary>
    public static string Redact(string text) => TokenPattern().Replace(text, Redacted);

    public static bool TryParse(string line, out LogEntry entry)
    {
        entry = null!;
        var parts = line.TrimEnd('\r').Split('\t');
        if (parts.Length != 4
            || !DateTimeOffset.TryParseExact(parts[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            || ParseLevel(parts[1]) is not { } level)
        {
            return false;
        }
        entry = new LogEntry(time, level, Unescape(parts[2]), Unescape(parts[3]));
        return true;
    }

    public static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Error => "ERROR",
        LogLevel.Warning => "WARNING",
        _ => "INFO",
    };

    private static LogLevel? ParseLevel(string s) => s switch
    {
        "ERROR" or "FEHLER" => LogLevel.Error, // German names: log files of older versions
        "WARNING" or "WARNUNG" => LogLevel.Warning,
        "INFO" => LogLevel.Info,
        _ => null,
    };

    // FileMode.Append is not an atomic append across handles (it seeks to the end once). So only one writer at a time:
    // the file is opened without write sharing (readers stay allowed); another writer holding it -> retry until
    // WriteWait is over. Counted in time, not in attempts: under load a writer that gets no processor time holds the file
    // much longer than a few attempts last. With wait = false (the last line found the file held past the wait, see
    // _held) a single attempt.
    private static void AppendExclusive(string file, byte[] bytes, bool wait)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                fs.Write(bytes);
                return;
            }
            catch (IOException) when (wait && waited.Elapsed < WriteWait && File.Exists(file))
            {
                Thread.Sleep(5);
            }
        }
    }

    private string FileFor(DateTimeOffset time) =>
        Path.Combine(Directory, Prefix + time.ToString(DateFormat, CultureInfo.InvariantCulture) + Extension);

    private IEnumerable<(string Path, DateTime Date)> LogFiles()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            yield break;
        }
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, Prefix + "*" + Extension))
        {
            var name = Path.GetFileName(path);
            var datePart = name[Prefix.Length..^Extension.Length];
            if (DateTime.TryParseExact(datePart, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                yield return (path, date);
            }
        }
    }

    // Backslash, tab, line breaks and other control characters are escaped: one entry is always exactly one line.
    private static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': break;
                case '\t': sb.Append(@"\t"); break;
                default:
                    if (char.IsControl(c) || c is '\u2028' or '\u2029')
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Unescape(string s)
    {
        if (!s.Contains('\\', StringComparison.Ordinal))
        {
            return s;
        }
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length)
            {
                sb.Append(s[i]);
                continue;
            }
            var n = s[++i];
            switch (n)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'u' when i + 4 < s.Length && int.TryParse(s.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
                    // shown as a visible placeholder, never re-created as a raw control character
                    sb.Append(CultureInfo.InvariantCulture, $"\\u{code:x4}");
                    i += 4;
                    break;
                default: sb.Append(n); break;
            }
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"medientagger_[A-Za-z0-9_-]{20,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}

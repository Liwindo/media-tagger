using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>One sync pair of the Nextcloud desktop client.</summary>
public sealed record SyncFolder(string Local, string Remote, bool Paused, bool VirtualFiles)
{
    private string Root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Local));

    public bool Contains(string localPath)
    {
        var full = Path.GetFullPath(localPath);
        return full.Equals(Root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Server path (relative to the user's files root) for a local file inside this folder.</summary>
    public string ToRemote(string localPath)
    {
        if (!Contains(localPath))
        {
            throw new ArgumentException("Path is not inside this sync folder", nameof(localPath));
        }
        var rel = Path.GetRelativePath(Root, Path.GetFullPath(localPath));
        if (rel == ".")
        {
            return Remote;
        }
        var tail = rel.Replace(Path.DirectorySeparatorChar, '/');
        return Remote == "/" ? "/" + tail : Remote + "/" + tail;
    }
}

public sealed record NextcloudAccount(Uri Url, string User, IReadOnlyList<SyncFolder> Folders)
{
    /// <summary>Longest matching folder wins (nested sync folders are possible).</summary>
    public SyncFolder? FolderFor(string localPath) =>
        Folders.Where(f => f.Contains(localPath)).OrderByDescending(f => Path.GetFullPath(f.Local).Length).FirstOrDefault();
}

/// <summary>
/// Reads accounts and sync folders from the Nextcloud desktop client's config (a QSettings INI file) at runtime,
/// so local paths never have to be written into the project.
/// </summary>
public static partial class SyncFolders
{
    public static IReadOnlyList<NextcloudAccount> Parse(string cfgPath)
    {
        var inAccounts = false;
        var raw = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var folders = new SortedDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (var line in File.ReadLines(cfgPath))
        {
            var t = line.Trim();
            if (t.StartsWith('[') && t.EndsWith(']'))
            {
                inAccounts = t.Equals("[Accounts]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var eq = t.IndexOf('=', StringComparison.Ordinal);
            if (!inAccounts || eq <= 0)
            {
                continue;
            }
            var m = Key().Match(t[..eq]);
            if (!m.Success)
            {
                continue;
            }
            var (acc, group, idx, name, value) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value.ToUpperInvariant(),
                IniValue(t[(eq + 1)..]));
            if (group.Length == 0)
            {
                Get(raw, acc)[name] = value;
            }
            else
            {
                var f = Get(folders, $"{acc}|{group.ToUpperInvariant()}|{idx}");
                f[name] = value;
                if (group.Equals("FoldersWithPlaceholders", StringComparison.OrdinalIgnoreCase))
                {
                    f.TryAdd("VIRTUALFILESMODE", "wincfapi");
                }
            }
        }

        var accounts = new List<NextcloudAccount>();
        foreach (var (acc, values) in raw)
        {
            if (!values.TryGetValue("URL", out var url) || !values.TryGetValue("DAV_USER", out var user)
                || !Uri.TryCreate(url.TrimEnd('/'), UriKind.Absolute, out var uri))
            {
                continue;
            }
            var list = folders.Where(kv => kv.Key.StartsWith(acc + "|", StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .Where(f => f.ContainsKey("LOCALPATH") && f.ContainsKey("TARGETPATH"))
                .Select(f => new SyncFolder(
                    Path.GetFullPath(f["LOCALPATH"].Replace('/', Path.DirectorySeparatorChar)),
                    NormalizeRemote(f["TARGETPATH"]),
                    f.TryGetValue("PAUSED", out var p) && p.Equals("true", StringComparison.OrdinalIgnoreCase),
                    f.TryGetValue("VIRTUALFILESMODE", out var v) && v.Length > 0 && !v.Equals("off", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Local, StringComparer.OrdinalIgnoreCase)
                .ToList();
            accounts.Add(new NextcloudAccount(uri, user, list));
        }
        return accounts;
    }

    /// <summary>
    /// Whether the Nextcloud client's configuration names at least one account - false if the client is not installed,
    /// never signed in or its file cannot be read (the window says "no account" instead of an exception).
    /// </summary>
    public static bool HasAccount(string cfgPath)
    {
        try
        {
            return File.Exists(cfgPath) && Parse(cfgPath).Count > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static NextcloudAccount FindAccount(IReadOnlyList<NextcloudAccount> accounts, Uri? url)
    {
        if (url is not null)
        {
            return accounts.FirstOrDefault(a => string.Equals(a.Url.ToString().TrimEnd('/'), url.ToString().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                ?? throw new ConfigException($"No Nextcloud client account for {url}");
        }
        return accounts.Count == 1
            ? accounts[0]
            : throw new ConfigException($"{accounts.Count} accounts found in the Nextcloud client - set server.url in config.json");
    }

    /// <summary>
    /// A QSettings INI value as one string (Qt's iniUnescapedStringList): text in "…" is taken as is (QSettings quotes
    /// values with , ; = " or outer spaces), outside quotes outer spaces are dropped and an unquoted ; starts a comment;
    /// escapes \\ \" \' \? \a \b \f \n \r \t \v, \x + hex digits and \ + octal digits. The program only reads single
    /// strings (paths, URL, user), so an unquoted comma (a list in Qt) stays part of the text.
    /// </summary>
    internal static string IniValue(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        var quoted = false;
        var lastLiteral = 0; // length of sb up to the last character that came from quotes or an escape (kept when trimming)
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '"')
            {
                quoted = !quoted;
                lastLiteral = sb.Length;
                continue;
            }
            if (c == ';' && !quoted)
            {
                break;
            }
            if (c != '\\' || i + 1 >= raw.Length)
            {
                if (sb.Length == 0 && !quoted && char.IsWhiteSpace(c))
                {
                    continue; // leading space outside quotes
                }
                sb.Append(c);
                if (quoted)
                {
                    lastLiteral = sb.Length;
                }
                continue;
            }
            var e = raw[++i];
            switch (e)
            {
                case 'x' or 'X':
                    var hex = 0;
                    var digits = 0;
                    while (i + 1 < raw.Length && Uri.IsHexDigit(raw[i + 1]) && digits < 4)
                    {
                        hex = (hex * 16) + Convert.ToInt32(raw[++i].ToString(), 16);
                        digits++;
                    }
                    sb.Append(digits == 0 ? 'x' : (char)hex);
                    break;
                case >= '0' and <= '7':
                    var oct = e - '0';
                    for (var n = 0; n < 2 && i + 1 < raw.Length && raw[i + 1] is >= '0' and <= '7'; n++)
                    {
                        oct = (oct * 8) + (raw[++i] - '0');
                    }
                    sb.Append((char)oct);
                    break;
                default:
                    sb.Append(e switch
                    {
                        'a' => '\a',
                        'b' => '\b',
                        'f' => '\f',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        'v' => '\v',
                        _ => e, // \\ \" \' \? and anything unknown: the character itself
                    });
                    break;
            }
            lastLiteral = sb.Length;
        }
        // trailing space outside quotes is not part of the value
        var end = sb.Length;
        while (end > lastLiteral && char.IsWhiteSpace(sb[end - 1]))
        {
            end--;
        }
        return sb.ToString(0, end);
    }

    private static string NormalizeRemote(string p)
    {
        var s = "/" + p.Trim().Trim('/');
        return s;
    }

    private static Dictionary<string, string> Get<TKey>(SortedDictionary<TKey, Dictionary<string, string>> d, TKey key) where TKey : notnull
    {
        if (!d.TryGetValue(key, out var v))
        {
            v = new Dictionary<string, string>(StringComparer.Ordinal);
            d[key] = v;
        }
        return v;
    }

    [GeneratedRegex(@"^(\d+)\\(?:(Folders|FoldersWithPlaceholders|Multifolders)\\(\d+)\\)?(\w+)$", RegexOptions.IgnoreCase)]
    private static partial Regex Key();
}

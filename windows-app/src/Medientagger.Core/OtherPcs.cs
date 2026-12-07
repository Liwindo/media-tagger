namespace Medientagger.Core;

/// <summary>Names of PCs as the server app stores them (tokens per PC).</summary>
public static class DeviceName
{
    public const int MaxLength = 64;

    /// <summary>This PC's name for the server: the Windows computer name.</summary>
    public static string ThisPc() => Clean(Environment.MachineName) ?? "PC";

    /// <summary>A name to send or show: without control or format characters, at most <see cref="MaxLength"/> characters; null when empty.</summary>
    public static string? Clean(string? name)
    {
        if (name is null)
        {
            return null;
        }
        var kept = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            var cat = char.GetUnicodeCategory(c);
            if (cat is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
                or System.Globalization.UnicodeCategory.PrivateUse)
            {
                kept.Append(' ');
                continue;
            }
            kept.Append(c);
        }
        var clean = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var info = new System.Globalization.StringInfo(clean);
        if (info.LengthInTextElements > MaxLength)
        {
            clean = info.SubstringByTextElements(0, MaxLength).TrimEnd();
        }
        return clean.Length == 0 ? null : clean;
    }
}

/// <summary>
/// Two PCs analysing the same Nextcloud account would remove each other's AI tags or lock them as "deleted by the
/// user" (each PC has its own catalog, and their results differ a little). The server app knows which of the account's
/// PCs (tokens) uploaded AI data; another PC that did so, and that the user did not accept for this PC, stops the runs
/// here: a full run started by hand asks first, a background run does not start. Revoking the other PC's token in the
/// Nextcloud settings ends it.
/// </summary>
public static class OtherPcs
{
    /// <summary>The other PCs that uploaded AI data and that the user has not accepted for this PC.</summary>
    public static IReadOnlyList<ServerDevice> Unconfirmed(ServerIdentity me, Uri server, IEnumerable<string> confirmed)
    {
        if (!me.KnowsDevices)
        {
            return [];
        }
        var accepted = confirmed.ToHashSet(StringComparer.Ordinal);
        return [.. me.Others.Where(d => d.LastAiUpload is not null && !accepted.Contains(Key(server, me.User, d.Id)))];
    }

    /// <summary>
    /// The entries that accept <paramref name="others"/> for this PC, added to <paramref name="confirmed"/> (each once).
    /// </summary>
    public static List<string> Accept(IEnumerable<string> confirmed, Uri server, string user, IEnumerable<ServerDevice> others)
    {
        var list = confirmed.ToList();
        foreach (var key in others.Select(d => Key(server, user, d.Id)))
        {
            if (!list.Contains(key, StringComparer.Ordinal))
            {
                list.Add(key);
            }
        }
        return list;
    }

    /// <summary>The PCs for the window: "LAPTOP (last on 27.11.2026), a PC without a name (…)".</summary>
    public static string Describe(IEnumerable<ServerDevice> pcs) => string.Join(", ", pcs.Select(d =>
    {
        var name = d.Name ?? Texts.Strings.Overview_OtherPcUnnamed;
        return d.LastAiUpload is { } at ? Texts.L10n.Format(Texts.Strings.Overview_OtherPcEntry, name, Texts.Times.Day(at)) : name;
    }));

    /// <summary>The PCs for the log (English, names only).</summary>
    public static string ForLog(IEnumerable<ServerDevice> pcs) => string.Join(", ", pcs.Select(d => d.Name ?? $"#{d.Id}"));

    /// <summary>A token id means something only on its server and for its user.</summary>
    public static string Key(Uri server, string user, long tokenId) =>
        $"{server.GetLeftPart(UriPartial.Path).TrimEnd('/')}|{user}|{tokenId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

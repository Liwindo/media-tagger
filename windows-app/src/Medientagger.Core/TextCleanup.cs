using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>
/// Cleans text read from images (taken over unchanged from a former Windows-OCR reader): one line per recognised line, garbage lines and near-duplicates (the same caption on several video frames)
/// dropped, limited to <see cref="MaxLength"/> characters.
/// </summary>
public static partial class TextCleanup
{
    public const int MaxLength = 2000;

    /// <summary>
    /// One line per recognised line. Drops noise: lines that are mostly not word-like (garbage from stylised or
    /// moving pictures, e.g. "wjNSCH( DIA") and near-duplicates (the same caption read slightly differently on
    /// several video frames, e.g. "SRSLY?" / "SRSLYt").
    /// </summary>
    public static string Clean(IEnumerable<string> lines)
    {
        var seen = new List<string>();
        var sb = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = Spaces().Replace(new string([.. raw.Where(c => !char.IsControl(c))]), " ").Trim();
            if (!LooksLikeText(line))
            {
                continue;
            }
            var key = new string([.. line.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
            if (seen.Any(k => Distance(k, key) <= Math.Max(1, Math.Min(k.Length, key.Length) / 6)))
            {
                continue;
            }
            seen.Add(key);
            if (sb.Length + line.Length + 1 > MaxLength)
            {
                break;
            }
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }
            sb.Append(line);
        }
        return sb.ToString();
    }

    /// <summary>At least 70 % of the letters are in word-like tokens, and one word-like token has 3+ letters.</summary>
    internal static bool LooksLikeText(string line)
    {
        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = tokens.Where(t => WordToken().IsMatch(t)).ToList();
        if (!words.Any(t => t.Count(char.IsLetter) >= 3))
        {
            return false;
        }
        return words.Sum(t => t.Count(char.IsLetter)) >= 0.7 * tokens.Sum(t => t.Count(char.IsLetter));
    }

    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3)
        {
            return int.MaxValue;
        }
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            prev[j] = j;
        }
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    // Opening quotes/brackets, then a word in normal casing (lower, Capitalised or ALL CAPS, inner hyphens/apostrophes)
    // or a number, then closing punctuation.
    [GeneratedRegex(@"^[""'„“‚‘(\[]*(?:\p{Lu}?\p{Ll}+(?:[-'’]\p{L}+)*|\p{Lu}+(?:[-'’]\p{Lu}+)*|\d+(?:[.,:]\d+)*)[.,!?:;""'“”‘’)\]…-]*$")]
    private static partial Regex WordToken();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

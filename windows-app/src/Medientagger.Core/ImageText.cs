using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Medientagger.Core;

/// <summary>
/// The text read in an image (<see cref="FileResult.Text"/>) as it goes to the server's private text search (server app
/// 0.4.0+, <c>texts/apply</c>). The server rejects the WHOLE request on invalid UTF-8 or a text longer than
/// <see cref="MaxLength"/> characters, so every text is made valid here first: unpaired surrogates removed (they would
/// become invalid JSON for PHP), NFC, line breaks unified, tabs to spaces, control characters except the line break
/// removed, runs of spaces collapsed, lines trimmed, empty lines dropped, cut to <see cref="MaxLength"/> characters
/// (Unicode code points, as the server counts). The server's own normalisation of the result can only shorten it.
/// </summary>
public static partial class ImageText
{
    /// <summary>The server app's limit (TextValidator::MAX_LENGTH); the reader keeps far less per image.</summary>
    public const int MaxLength = 2000;

    /// <summary>The text to send; "" when there is none (= remove it on the server).</summary>
    public static string ForServer(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var paired = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                paired.Append(c).Append(text[++i]);
            }
            else if (!char.IsSurrogate(c))
            {
                paired.Append(c);
            }
        }
        var s = paired.ToString().Normalize(NormalizationForm.FormC).Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Replace('\t', ' ');
        var clean = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '\n' || !char.IsControl(c))
            {
                clean.Append(c);
            }
        }
        var lines = clean.ToString().Split('\n')
            .Select(l => Spaces().Replace(l, " ").Trim())
            .Where(l => l.Length > 0);
        var result = string.Join('\n', lines);
        return Cut(result, MaxLength);
    }

    /// <summary>Fingerprint of a text as sent (to know whether the server already has it).</summary>
    public static string Hash(string serverText) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serverText)));

    /// <summary>At most <paramref name="max"/> code points, never splitting a surrogate pair.</summary>
    private static string Cut(string s, int max)
    {
        var points = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (++points > max)
            {
                return s[..i].TrimEnd();
            }
            if (char.IsHighSurrogate(s[i]))
            {
                i++; // the pair counts once
            }
        }
        return s;
    }

    [GeneratedRegex("[ \u00A0]{2,}")]
    private static partial Regex Spaces();
}

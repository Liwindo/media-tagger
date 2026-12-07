using System.Globalization;
using System.Text.RegularExpressions;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// The acceptable error rate of the reviewed sample, chosen by the user: a free number from 0.5 to 20 % with one decimal
/// place, default 2 %, set in the setup, the setup assistant and the solution assistant. Kept in tenths of a percent, so
/// that the typed value, the
/// stored value and the text never disagree by a rounding error. A sample passes only BELOW the limit - exactly at it is
/// locked (as it always was with 2 %).
/// </summary>
public sealed partial record ErrorLimit
{
    public const int MinTenths = 5;
    public const int MaxTenths = 200;
    public const int DefaultTenths = 20;

    public static ErrorLimit Default { get; } = new(DefaultTenths);

    public static ErrorLimit Minimum { get; } = new(MinTenths);

    public static ErrorLimit Maximum { get; } = new(MaxTenths);

    public ErrorLimit(int tenths)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tenths, MinTenths);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tenths, MaxTenths);
        Tenths = tenths;
    }

    /// <summary>The limit in tenths of a percent (20 = 2.0 %).</summary>
    public int Tenths { get; }

    /// <summary>The limit as a fraction (0.02). One division of integers - the same double as wrong / tags at the same value.</summary>
    public double Rate => Tenths / 1000.0;

    /// <summary>A measured error rate passes: strictly below the limit.</summary>
    public bool Passes(double rate) => rate < Rate;

    /// <summary>
    /// The limit as the user reads it ("2 %", "2,5 %"; English "2.5%"): the number in Windows' regional format, the percent
    /// sign as the window language writes it; <paramref name="english"/>: for the log.
    /// </summary>
    public string Text(bool english = false)
    {
        var culture = english ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;
        var pattern = english ? L10n.InEnglish(nameof(Strings.Common_Percent)) : Strings.Common_Percent;
        return string.Format(culture, pattern, (Tenths / 10.0).ToString("0.#", culture));
    }

    /// <summary>The number as typed into the field ("2", "2,5"): without the percent sign, in Windows' regional format.</summary>
    public string Number() => (Tenths / 10.0).ToString("0.#", CultureInfo.CurrentCulture);

    /// <summary>
    /// What the user typed: "2,5", "2.5", "2,5 %", " 3 ". Null unless it is a number from 0.5 to 20 with at most one decimal
    /// place (comma or point, whatever the regional format - both are common for German users).
    /// </summary>
    public static ErrorLimit? Parse(string? input)
    {
        if (input is null)
        {
            return null;
        }
        var s = input.Trim();
        if (s.EndsWith('%'))
        {
            s = s[..^1].TrimEnd();
        }
        var m = Typed().Match(s);
        if (!m.Success)
        {
            return null;
        }
        var tenths = int.Parse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture) * 10 +
                     (m.Groups[2].Success ? m.Groups[2].Value[0] - '0' : 0);
        return tenths is >= MinTenths and <= MaxTenths ? new ErrorLimit(tenths) : null;
    }

    /// <summary>
    /// config.json → analysis.maxErrorPercent (a JSON number): null unless 0.5 to 20 with at most one decimal place.
    /// </summary>
    public static ErrorLimit? FromPercent(double percent)
    {
        if (!double.IsFinite(percent))
        {
            return null;
        }
        var tenths = Math.Round(percent * 10);
        return Math.Abs(percent * 10 - tenths) < 1e-6 && tenths is >= MinTenths and <= MaxTenths ? new ErrorLimit((int)tenths) : null;
    }

    /// <summary>The value written into config.json ("2", "2.5").</summary>
    public string Json() => (Tenths / 10.0).ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>
    /// The smallest limit in steps of 0.5 % that the measured <paramref name="wrong"/> of <paramref name="tags"/> would pass
    /// (the solution assistant's suggestion for "raise the limit"); null if even the maximum would not do. Integer
    /// arithmetic: wrong / tags &lt; t / 1000 exactly when wrong * 1000 &lt; t * tags.
    /// </summary>
    public static ErrorLimit? SmallestPassing(int wrong, int tags)
    {
        if (tags <= 0 || wrong < 0)
        {
            return null;
        }
        var t = (int)Math.Min((long)wrong * 1000 / tags + 1, MaxTenths + 1L); // smallest tenths with wrong * 1000 < t * tags
        t = Math.Max(MinTenths, (t + 4) / 5 * 5);                              // up to the next 0.5 % step
        return t <= MaxTenths ? new ErrorLimit(t) : null;
    }

    public override string ToString() => Json() + " %";

    // digits (at most 3) and at most one decimal place after a comma or point
    [GeneratedRegex(@"^([0-9]{1,3})(?:[.,]([0-9]))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Typed();
}

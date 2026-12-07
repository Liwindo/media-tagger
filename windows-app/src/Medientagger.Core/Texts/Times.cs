using System.Globalization;

namespace Medientagger.Core.Texts;

/// <summary>
/// Dates and times as the user wants them in every language and on every PC (day before month,
/// 24 hours - the English log showed "MM-dd" before). One place for every time the window shows.
/// </summary>
public static class Times
{
    /// <summary>Day, month and time (log rows of the diagnostics page).</summary>
    public const string DayAndTime = "dd.MM. HH:mm:ss";

    /// <summary>The full date and time.</summary>
    public const string DateAndTime = "dd.MM.yyyy HH:mm:ss";

    /// <summary>A point in time in this PC's time zone, as <see cref="DateAndTime"/>.</summary>
    public static string Shown(DateTimeOffset at) => at.ToLocalTime().ToString(DateAndTime, CultureInfo.InvariantCulture);

    /// <summary>The day of a point in time in this PC's time zone ("dd.MM.yyyy").</summary>
    public static string Day(DateTimeOffset at) => at.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    /// <summary>A local time (no time zone), as <see cref="DateAndTime"/>.</summary>
    public static string Shown(DateTime local) => local.ToString(DateAndTime, CultureInfo.InvariantCulture);
}

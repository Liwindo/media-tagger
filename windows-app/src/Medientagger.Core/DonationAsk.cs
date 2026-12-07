namespace Medientagger.Core;

/// <summary>Which request for support the overview shows.</summary>
public enum DonationRequest
{
    /// <summary>No request now.</summary>
    None,

    /// <summary>The thanks once the first full run has analysed everything (once).</summary>
    Thanks,

    /// <summary>The request at most once a year after the thanks.</summary>
    Yearly,
}

/// <summary>
/// When the overview asks for support: once as a thanks when the first full run has analysed everything, then at most
/// once a year - at the earliest a year after the last request ended, only when the program analysed files in the past
/// year and never during a run. "Donate" and "Later" end a request until the next year, "Don't ask again" for good. Without
/// a donation page there is no request.
/// </summary>
public static class DonationAsk
{
    /// <summary>The least time between two requests.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(365);

    /// <summary>The start of "the past year" whose analysed files the yearly request names and needs.</summary>
    public static DateTimeOffset YearBefore(DateTimeOffset now) => now - Interval;

    /// <param name="settings">The donation settings of this PC.</param>
    /// <param name="page">The donation page; null: none.</param>
    /// <param name="everythingAnalysed">The full run has analysed every file (the overview's next step "done").</param>
    /// <param name="running">A run is going on.</param>
    /// <param name="now">The time now.</param>
    /// <param name="analysedPastYear">Files analysed since <see cref="YearBefore"/>.</param>
    public static DonationRequest Due(LocalSettings settings, Uri? page, bool everythingAnalysed, bool running,
        DateTimeOffset now, int analysedPastYear)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (page is null || settings.DonationAskOff)
        {
            return DonationRequest.None;
        }
        if (!settings.DonationThanksDone)
        {
            return everythingAnalysed ? DonationRequest.Thanks : DonationRequest.None;
        }
        return !running && settings.DonationAskedAt is { } last && now - last >= Interval && analysedPastYear > 0
            ? DonationRequest.Yearly
            : DonationRequest.None;
    }

    /// <summary>A request ended: "Donate" or "Later" (<paramref name="forGood"/> false) until the next year, "Don't ask
    /// again" for good.</summary>
    public static void End(LocalSettings settings, DateTimeOffset now, bool forGood)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.DonationThanksDone = true;
        settings.DonationAskedAt = now; // the next request a year from now
        settings.DonationAskOff |= forGood;
    }

    /// <summary>
    /// Settings of a version without the yearly request: the thanks ended, but when is unknown - the year starts now.
    /// True when the settings changed (to be saved).
    /// </summary>
    public static bool StartYear(LocalSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.DonationThanksDone || settings.DonationAskedAt is not null)
        {
            return false;
        }
        settings.DonationAskedAt = now; // the year starts now
        return true;
    }
}

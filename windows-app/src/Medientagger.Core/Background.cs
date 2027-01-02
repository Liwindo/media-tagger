using Medientagger.Core.Texts;
using System.Globalization;

namespace Medientagger.Core;

/// <summary>When new photos (and an unfinished full run) are analysed without a click (settings).</summary>
public enum NewPhotosMode
{
    /// <summary>Default: in the background while the PC is not used; pauses as soon as it is used again.</summary>
    Idle,

    /// <summary>Daily at a fixed time (runs until done, the user can pause it).</summary>
    Time,

    /// <summary>Only with "Lauf starten / fortsetzen".</summary>
    Manual,
}

/// <summary>
/// Everything the decision needs, read by the caller (the app) right before asking. <see cref="Situation"/>: the verdict
/// on what else runs on the PC (null: not read); <see cref="SituationSettling"/>: it is good again after a hold, but not
/// yet for long enough (<see cref="SituationSettle"/>).
/// </summary>
public sealed record BackgroundCheck(
    bool FullRunStarted,
    bool Released,
    bool RunActive,
    bool OllamaReady,
    bool HasToken,
    bool OnBattery,
    TimeSpan Idle,
    bool DisplayKeptOn,
    DateTime Now,
    DateOnly? LastTimedRun,
    bool OtherPcAnalyses = false,
    Assessment? Situation = null,
    bool SituationSettling = false);

/// <summary>The answer: start now (<see cref="Start"/>) or why not; <see cref="RunDate"/> = the day a timed run counts for.</summary>
public sealed record BackgroundDecision(bool Start, LocalText Reason, DateOnly? RunDate = null);

/// <summary>
/// Rules for runs without a click: configurable, default in the background while the PC is
/// not used; it also continues the full run once the user has started it by hand (a long run spread over idle times),
/// and pauses as soon as the PC is used again. Never on battery, never without release, token or Ollama, never while
/// another PC of the account analyses and the user has not accepted it for this PC. When it would start, other programs
/// that need the graphics card or the memory still come first (<see cref="Medientagger.Core.Situation"/>).
/// </summary>
public static class BackgroundPolicy
{
    /// <summary>Input within this time means the user is back: a background run pauses.</summary>
    public static readonly TimeSpan ActiveAgain = TimeSpan.FromSeconds(5);

    /// <summary>A timed run starts within this window after the set time (a PC switched on later waits for the next day).</summary>
    public static readonly TimeSpan TimeWindow = TimeSpan.FromHours(2);

    public static BackgroundDecision Decide(NewPhotosMode mode, TimeOnly at, TimeSpan idleNeeded, BackgroundCheck s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var d = DecideBySettings(mode, at, idleNeeded, s);
        return !d.Start ? d
            : s.Situation is { Go: false } held ? new(false, Waits(held.Text))
            : s.SituationSettling ? new(false, Waits(LocalText.Of(nameof(Strings.Situation_Settling))))
            : d;
    }

    // "waiting (other programs use …)", as the setup page shows the other reasons
    private static LocalText Waits(LocalText why) => new(L10n.Text(nameof(Strings.Bg_Waits), why.Ui), L10n.InEnglish(nameof(Strings.Bg_Waits), why.English));

    private static BackgroundDecision DecideBySettings(NewPhotosMode mode, TimeOnly at, TimeSpan idleNeeded, BackgroundCheck s)
    {
        static BackgroundDecision No(string key) => new(false, LocalText.Of(key));
        if (mode == NewPhotosMode.Manual)
        {
            return No(nameof(Strings.Bg_SettingManual));
        }
        if (!s.FullRunStarted)
        {
            return No(nameof(Strings.Bg_NotStarted));
        }
        if (s.RunActive)
        {
            return No(nameof(Strings.Bg_RunActive));
        }
        if (!s.Released)
        {
            return No(nameof(Strings.Bg_NotReleased));
        }
        if (!s.OllamaReady)
        {
            return No(nameof(Strings.Bg_NoOllama));
        }
        if (!s.HasToken)
        {
            return No(nameof(Strings.Bg_NoToken));
        }
        if (s.OtherPcAnalyses)
        {
            return No(nameof(Strings.Bg_OtherPc)); // two analysing PCs remove each other's AI tags (OtherPcs)
        }
        if (s.OnBattery)
        {
            return No(nameof(Strings.Bg_Battery));
        }
        if (mode == NewPhotosMode.Idle)
        {
            if (s.DisplayKeptOn)
            {
                return No(nameof(Strings.Bg_DisplayHeld));
            }
            return s.Idle >= idleNeeded ? new(true, LocalText.Of(nameof(Strings.Bg_Idle))) : No(nameof(Strings.Bg_InUse));
        }
        // daily at a fixed time: today's slot, or yesterday's if its window reaches past midnight
        var today = DateOnly.FromDateTime(s.Now);
        foreach (var day in new[] { today, today.AddDays(-1) })
        {
            var start = day.ToDateTime(at);
            if (s.Now >= start && s.Now < start + TimeWindow)
            {
                return s.LastTimedRun == day ? No(nameof(Strings.Bg_DoneToday)) : new(true, LocalText.Of(nameof(Strings.Bg_Time), Clock(at)), day);
            }
        }
        return new(false, LocalText.Of(nameof(Strings.Bg_WaitsFor), Clock(at)));
    }

    /// <summary>A background run in idle mode pauses as soon as the PC is used again.</summary>
    public static bool ShouldPause(NewPhotosMode mode, TimeSpan idle, bool displayKeptOn) =>
        mode == NewPhotosMode.Idle && (idle < ActiveAgain || displayKeptOn);

    public static string Clock(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>Remaining time of a run, estimated from the measured time per file.</summary>
public static class RunEstimate
{
    public static TimeSpan? Remaining(int openFiles, double? averageMs) =>
        averageMs is > 0 ? TimeSpan.FromMilliseconds(openFiles * averageMs.Value) : null;


    public static string Text(TimeSpan t) => t.TotalMinutes < 1 ? Strings.Estimate_UnderMinute
        : t.TotalHours < 1 ? L10n.Plural((long)Math.Ceiling(t.TotalMinutes), Strings.Estimate_Minutes_One, Strings.Estimate_Minutes_Other)
        : t.TotalHours < 48 ? L10n.Plural((long)Math.Round(t.TotalHours), Strings.Estimate_Hours_One, Strings.Estimate_Hours_Other)
        : L10n.Format(Strings.Estimate_Days, Math.Round(t.TotalDays, 1), Math.Round(t.TotalHours));

    /// <summary>For the small number tile: "40 s", "12 min", "37 h", "2.5 days".</summary>
    public static string Tile(TimeSpan t) => t.TotalMinutes < 1 ? $"{Math.Ceiling(t.TotalSeconds):0} s"
        : t.TotalHours < 1 ? $"{Math.Ceiling(t.TotalMinutes):0} min"
        : t.TotalHours < 48 ? $"{Math.Round(t.TotalHours):0} h"
        : L10n.Format(Strings.Estimate_TileDays, Math.Round(t.TotalDays, 1));
}

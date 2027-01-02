namespace Medientagger.Core;

/// <summary>
/// When the app itself points to words missing from the term list (<see cref="TermGaps.For"/>), so that nobody has to look
/// for them on the term list page:
/// <list type="bullet">
/// <item>the first full run by hand asks once whether to add them first - then only the sample's files are analysed again
/// for them, later every related file;</item>
/// <item>once the full run was started, the overview shows a hint as soon as enough words come together; any of its buttons
/// ends it, and it comes back only after a pause and with enough words it did not show; "Don't show again" ends it for
/// good. Never while a run is active: the term list page changes nothing then.</item>
/// </list>
/// The state is kept per PC in <see cref="LocalSettings"/>.
/// </summary>
public static class TermPrompt
{
    /// <summary>The hint needs at least this many words.</summary>
    public const int HintMinWords = 5;

    /// <summary>After the hint was ended, it comes again only with at least this many words it did not show.</summary>
    public const int HintNewWords = 5;

    /// <summary>... and not before this pause (about three months).</summary>
    public static readonly TimeSpan HintPause = TimeSpan.FromDays(91);

    /// <summary>How many words the hint names as examples.</summary>
    public const int HintExamples = 3;

    /// <summary>The first full run by hand asks about <paramref name="words"/> missing words - once, and only if there are any.</summary>
    public static bool AskBeforeFullRun(LocalSettings settings, int words)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return words > 0 && !settings.FullRunStarted && !settings.TermQuestionDone;
    }

    /// <summary>The question was answered ("to the term list" or "start the run"): it does not come again.</summary>
    public static void Asked(LocalSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.TermQuestionDone = true;
    }

    /// <summary>Whether the overview shows the hint now for <paramref name="words"/> (the words missing from the term list).</summary>
    public static bool HintDue(LocalSettings settings, IReadOnlyList<string> words, bool running, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(words);
        if (settings.TermHintOff || running || !settings.FullRunStarted || words.Count < HintMinWords)
        {
            return false;
        }
        if (settings.TermHintAt is not { } last)
        {
            return true;
        }
        if (now - last < HintPause)
        {
            return false;
        }
        var shown = settings.TermHintWords.ToHashSet(StringComparer.Ordinal);
        return words.Count(w => !shown.Contains(w)) >= HintNewWords;
    }

    /// <summary>Whether the hint could be due at all - checked before the words are counted (they take a moment).</summary>
    public static bool HintPossible(LocalSettings settings, bool running, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return !settings.TermHintOff && !running && settings.FullRunStarted && (settings.TermHintAt is not { } last || now - last >= HintPause);
    }

    /// <summary>A button of the hint ended it with <paramref name="words"/> shown: until the pause and new words, or for good.</summary>
    public static void EndHint(LocalSettings settings, IReadOnlyList<string> words, DateTimeOffset now, bool forGood)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(words);
        settings.TermHintAt = now;
        settings.TermHintWords = [.. words];
        if (forGood)
        {
            settings.TermHintOff = true;
        }
    }
}

namespace Medientagger.Core;

/// <summary>The steps of the setup assistant (step by step, each step checks itself).</summary>
public enum SetupStep
{
    Language,
    Account,
    Token,
    Ai,
    Folders,
    Sample,
}

/// <summary>When the setup assistant opens by itself.</summary>
public static class SetupState
{
    /// <summary>What the program needs before it can tag anything: a Nextcloud account, a token, folders and a sample.</summary>
    public static bool IsIncomplete(bool hasAccount, bool hasToken, bool hasFolders, bool hasSample) =>
        !(hasAccount && hasToken && hasFolders && hasSample);

    /// <summary>
    /// At the start the assistant opens only while the setup is incomplete and the user has neither finished nor skipped
    /// it - a set-up PC never sees it again unless it is started from the setup page.
    /// </summary>
    public static bool OpensAtStart(LocalSettings settings, bool incomplete) => incomplete && !settings.SetupDone;

    /// <summary>
    /// The step the assistant was left at for a restart (<see cref="LocalSettings.WizardResumeStep"/>): returned once and
    /// cleared (the caller saves the settings), kept inside the steps that exist; null = the assistant was not left for a
    /// restart. It opens at that step whether or not the setup is complete - the user was in the middle of it.
    /// </summary>
    public static int? TakeResumeStep(LocalSettings settings)
    {
        var step = settings.WizardResumeStep;
        settings.WizardResumeStep = null;
        return step is { } s ? Math.Clamp(s, 0, Enum.GetValues<SetupStep>().Length - 1) : null;
    }
}

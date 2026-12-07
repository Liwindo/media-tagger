namespace Medientagger.Core;

/// <summary>
/// Runtime path discovery. Nothing machine-specific is hard-coded anywhere in the project.
/// <list type="bullet">
/// <item>Local data (not synced): "dataDir" in medientagger.local.json next to the program, else
///       %LOCALAPPDATA%\medientagger (see <see cref="AppLocations"/>).</item>
/// <item>Nextcloud client config: %APPDATA%\Nextcloud\nextcloud.cfg</item>
/// <item>Settings + vocabulary: <see cref="AppLocations"/>.</item>
/// </list>
/// </summary>
public static class MedientaggerPaths
{
    public const string LocalSettingsFile = AppLocations.PointerFileName;

    // The pointer file only changes through the setup page, which restarts the program -> read once per process.
    private static readonly Lazy<string> PointerDataDir = new(() => AppLocations.DataDirFor(AppContext.BaseDirectory));

    public static string LocalHome => PointerDataDir.Value;

    public static string NextcloudCfg => DefaultNextcloudCfg;

    private static string DefaultNextcloudCfg =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nextcloud", "nextcloud.cfg");

    /// <summary>Live SQLite catalog - local only (a live database inside the sync folder would cause conflicts).</summary>
    public static string Database => Path.Combine(LocalHome, "medientagger.db");

    /// <summary>Log files (one per day, see <see cref="AppLog"/>) - local only.</summary>
    public static string LogDirectory => Path.Combine(LocalHome, "logs");

    /// <summary>Per-PC window preferences (see <see cref="LocalSettings"/>) - local only.</summary>
    public static string SettingsFile => Path.Combine(LocalHome, "settings.json");

}

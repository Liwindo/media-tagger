namespace Medientagger.Core;

/// <summary>What one removal did: deleted items, items that could not be deleted (with the reason), or why nothing was
/// deleted at all.</summary>
public sealed record UninstallResult(IReadOnlyList<string> Deleted, IReadOnlyList<string> Failed, string? Refused)
{
    public bool Complete => Refused is null && Failed.Count == 0;
}

/// <summary>
/// The program's part of an uninstall ("Medientagger.exe --uninstall [--delete-data]", run by the installer's
/// uninstaller before it removes the program files; it asks, default keep). Removes this program's
/// autostart entry; with "delete local data" also the program's own items in the local data folder and the stored
/// token. Never deleted: settings in their own place (e.g. a Nextcloud folder other PCs use), Ollama and its models, the
/// tags on the server. The data folder can be any folder the user chose (on a developer PC it also holds build tools),
/// so only the known items are deleted - never a folder as a whole.
/// </summary>
public static class Uninstall
{
    public const string Argument = "--uninstall";
    public const string DeleteDataArgument = "--delete-data";

    /// <summary>
    /// The items "delete local data" removes: <see cref="AppLocations.DataItems"/> in the data folder, plus settings and
    /// vocabularies when they have no place of their own (they live in the data folder then). In the development project
    /// the settings are the project's files and always stay.
    /// </summary>
    public static IReadOnlyList<string> LocalDataItems(AppLocations l)
    {
        var data = Path.GetFullPath(l.DataDir);
        var items = AppLocations.DataItems.Select(i => Path.Combine(data, i)).ToList();
        var settingsInData = string.Equals(Path.GetFullPath(l.ConfigDir).TrimEnd('\\'), data.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (settingsInData)
        {
            items.AddRange(AppLocations.ConfigItems.Select(i => Path.Combine(data, i)));
        }
        return items;
    }

    /// <summary>
    /// Deletes <see cref="LocalDataItems"/>; then the data folder itself if nothing else is left in it. A linked folder
    /// (junction/symbolic link) is removed as a link - what it points to stays. Refuses (deletes nothing) when the data
    /// folder lies in a synced folder: what is there may belong to other PCs.
    /// </summary>
    public static UninstallResult DeleteLocalData(AppLocations l, IEnumerable<string> syncFolders)
    {
        var data = Path.GetFullPath(l.DataDir);
        if (AppLocations.SyncedFolderOf(data, syncFolders) is { } synced)
        {
            return new UninstallResult([], [], $"the local data folder {data} lies in the synced folder {synced}");
        }
        var deleted = new List<string>();
        var failed = new List<string>();
        foreach (var item in LocalDataItems(l))
        {
            try
            {
                if (File.Exists(item))
                {
                    File.Delete(item);
                }
                else if (Directory.Exists(item) && (File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(item); // a link: only the link itself, what it points to stays
                }
                else if (Directory.Exists(item))
                {
                    // the logs and backup folders (the only folders among the items): only our own files, the folder
                    // only when nothing else is left in it - such a folder in a chosen data folder may be the user's
                    var folder = Path.GetFileName(item);
                    foreach (var own in Directory.EnumerateFiles(item).Where(f => AppLocations.IsOwnFileIn(folder, Path.GetFileName(f))).ToList())
                    {
                        File.Delete(own);
                        deleted.Add(own);
                    }
                    if (Directory.EnumerateFileSystemEntries(item).Any())
                    {
                        continue;
                    }
                    Directory.Delete(item);
                }
                else
                {
                    continue;
                }
                deleted.Add(item);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{item}: {e.Message}");
            }
        }
        try
        {
            if (Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any())
            {
                Directory.Delete(data);
                deleted.Add(data);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            failed.Add($"{data}: {e.Message}");
        }
        return new UninstallResult(deleted, failed, null);
    }

    /// <summary>Removes the autostart entry if it starts this exe (an entry of another installation stays).</summary>
    public static bool RemoveAutostart(IRunKey key, string exePath)
    {
        var autostart = new Autostart(key, exePath);
        if (!autostart.IsEnabled)
        {
            return false;
        }
        autostart.Set(false);
        return true;
    }

    /// <summary>
    /// Deletes the stored tokens of these servers (the accounts of the Nextcloud client; also under old entry names).
    /// Without any server - no client configuration, or no account in it - every token this program stored goes,
    /// since none of them can be told apart then. With accounts only theirs: on a developer PC the test
    /// installations share the credential store with the real one, and a sandbox uninstall must not take the real token.
    /// Returns how many servers had one.
    /// </summary>
    public static int DeleteTokens(TokenVault vault, IEnumerable<Uri> servers)
    {
        ArgumentNullException.ThrowIfNull(vault);
        var list = servers.Distinct().ToList();
        return list.Count == 0 ? vault.DeleteAll() : list.Count(vault.Delete);
    }
}

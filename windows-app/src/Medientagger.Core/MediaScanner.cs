using System.IO.Enumeration;

namespace Medientagger.Core;

public enum MediaKind
{
    Image,
    Gif,
    Video,
}

/// <summary>A media file found on disk, identified by its server path (identical on every PC).</summary>
public sealed record ScannedFile(string RemotePath, long Size, long MtimeUnixMs, MediaKind Kind);

/// <summary>
/// Finds images and videos inside the selected folders of the Nextcloud sync folders.
/// Read-only: only directory listings and file attributes are read, never file contents.
/// Only the formats the user switched on are reported (<see cref="FileSettings"/>; RAW is off unless switched on).
/// </summary>
public static class MediaScanner
{
    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: the content of a cloud placeholder is not on this PC.</summary>
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN: the listing of a cloud placeholder folder is not on this PC.</summary>
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private const FileAttributes NotHere = FileAttributes.Offline | RecallOnDataAccess | RecallOnOpen;

    /// <summary>
    /// "Online only": a cloud placeholder (Nextcloud "virtual files") whose content is not on this PC - reading it would
    /// make the Nextcloud client download it. Never read, only counted (hint on the folders page).
    /// </summary>
    public static bool IsOnlineOnly(FileAttributes attributes) => (attributes & NotHere) != 0;

    /// <summary>
    /// A symbolic link or junction: may lead out of the sync folder, never followed. Cloud placeholders are reparse points
    /// too (Nextcloud "virtual files": every file and folder, also the downloaded ones - probed), but no links.
    /// Unreadable = treated as a link (fail closed).
    /// </summary>
    public static bool IsLink(string path, bool directory)
    {
        try
        {
            return (directory ? new DirectoryInfo(path).LinkTarget : new FileInfo(path).LinkTarget) is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>A file the analysis may open: on this PC, no link (a downloaded cloud placeholder counts as local).</summary>
    public static bool IsLocalFile(string path)
    {
        var a = File.GetAttributes(path);
        return !IsOnlineOnly(a) && ((a & FileAttributes.ReparsePoint) == 0 || !IsLink(path, directory: false));
    }

    private sealed record Entry(string Path, FileAttributes Attributes, long Length, DateTimeOffset LastWriteUtc);

    public static MediaKind? KindOf(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (name.StartsWith('.') || name.StartsWith('~'))
        {
            return null; // client temp files, editor lock files
        }
        return MediaFormats.Of(name)?.Kind;
    }

    /// <summary>
    /// Maps a selected server path (e.g. "/Photos/Holidays") to the local directory of the sync folder
    /// that contains it. Returns null if no sync folder covers it. Rejects '.'/'..' segments.
    /// </summary>
    public static (SyncFolder Folder, string LocalDir)? ResolveRemoteDir(NextcloudAccount account, string remoteDir)
    {
        var norm = NormalizeRemote(remoteDir);
        var best = account.Folders
            .Where(f => norm == f.Remote || norm.StartsWith(f.Remote == "/" ? "/" : f.Remote + "/", StringComparison.Ordinal))
            .OrderByDescending(f => f.Remote.Length)
            .FirstOrDefault();
        if (best is null)
        {
            return null;
        }
        var rest = norm.Length > best.Remote.Length ? norm[best.Remote.Length..].TrimStart('/') : "";
        var local = rest.Length == 0 ? best.Local : Path.Combine(best.Local, rest.Replace('/', Path.DirectorySeparatorChar));
        local = Path.GetFullPath(local);
        return best.Contains(local) ? (best, local) : null;
    }

    public static string NormalizeRemote(string remote)
    {
        var parts = remote.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".." || p.Any(char.IsControl)))
        {
            throw new ConfigException($"Invalid server path: '{remote}'");
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>
    /// Enumerates the media on this PC below the given server directories. Paths under <paramref name="excludeLocalDirs"/>
    /// (e.g. the project folder) are skipped. Missing or inaccessible directories are skipped silently. Links are never
    /// followed; hidden and system files are skipped. Media that are only online (cloud placeholders without content) are
    /// not returned but added to <paramref name="onlineOnly"/> while the result is enumerated - their content is never read.
    /// Only formats switched on in <paramref name="files"/> (default: <see cref="FileSettings.Default"/>) are reported.
    /// </summary>
    public static IEnumerable<ScannedFile> Scan(NextcloudAccount account, IEnumerable<string> remoteDirs,
        IReadOnlyCollection<string> excludeLocalDirs, IEnumerable<string>? excludedRemoteDirs, ICollection<ScannedFile>? onlineOnly = null,
        FileSettings? files = null, CancellationToken ct = default)
    {
        var formats = files ?? FileSettings.Default;
        var excludedLocal = (excludedRemoteDirs ?? []).Select(r => ResolveRemoteDir(account, r)?.LocalDir).OfType<string>();
        var excludes = excludeLocalDirs.Concat(excludedLocal)
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)) + Path.DirectorySeparatorChar).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
            ReturnSpecialDirectories = false,
        };
        foreach (var remoteDir in remoteDirs)
        {
            if (ResolveRemoteDir(account, remoteDir) is not { } resolved || !Directory.Exists(resolved.LocalDir))
            {
                continue;
            }
            var entries = new FileSystemEnumerable<Entry>(resolved.LocalDir,
                (ref FileSystemEntry e) => new Entry(e.ToFullPath(), e.Attributes, e.Length, e.LastWriteTimeUtc), options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
                // never into links (they may lead out of the sync folder) nor into folders whose listing is not on this
                // PC (opening them would make the Nextcloud client fetch it); cloud placeholder folders are fine
                ShouldRecursePredicate = (ref FileSystemEntry e) =>
                    !IsOnlineOnly(e.Attributes) && ((e.Attributes & FileAttributes.ReparsePoint) == 0 || !IsLink(e.ToFullPath(), directory: true)),
            };
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = entry.Path;
                if (KindOf(path) is not { } kind || !formats.Knows(path) || excludes.Any(e => path.StartsWith(e, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                var online = IsOnlineOnly(entry.Attributes);
                if (!online && (entry.Attributes & FileAttributes.ReparsePoint) != 0 && IsLink(path, directory: false))
                {
                    continue;
                }
                // Nested sync folders: the most specific folder decides the server path.
                var folder = account.FolderFor(path) ?? resolved.Folder;
                var remote = folder.ToRemote(path);
                if (!seen.Add(remote))
                {
                    continue; // overlapping selections
                }
                var file = new ScannedFile(remote, entry.Length, entry.LastWriteUtc.ToUnixTimeMilliseconds(), kind);
                if (online)
                {
                    onlineOnly?.Add(file);
                    continue;
                }
                yield return file;
            }
        }
    }
}

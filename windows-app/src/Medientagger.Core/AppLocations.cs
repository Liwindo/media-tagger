using System.Text.Json;
using System.Text.Json.Nodes;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>A place cannot be changed for a reason the window shows (models or a database already there, Ollama using the
/// models): <see cref="Text"/> is in the UI language, the message (for the log) English.</summary>
public sealed class PlaceException(LocalText text) : IOException(text.English)
{
    public LocalText Text => text;
}

/// <summary>
/// Where the program keeps its things (three places, all selectable):
/// <list type="number">
/// <item><see cref="ConfigDir"/>: settings + vocabulary (config.json, vocabulary.json). May be in a Nextcloud folder, then
///       several PCs share them. Default: the local data folder. Development: the project folder.</item>
/// <item><see cref="DataDir"/>: database, logs, window settings, backups - local only, never in a synced folder (a live
///       SQLite database in a sync folder causes conflicts). Default %LOCALAPPDATA%\medientagger.</item>
/// <item><see cref="ModelsDir"/>: the AI models (~14 GB). null = Ollama's own default.</item>
/// </list>
/// The choice is stored in medientagger.local.json next to the program (written by the installer / the setup page;
/// relative paths are relative to the program folder, so everything can live in the program folder).
/// </summary>
public sealed partial record AppLocations(string AppDir, string ConfigDir, string DataDir, string? ModelsDir)
{
    public const string PointerFileName = "medientagger.local.json";

    /// <summary>Default files shipped with the program (copied to <see cref="ConfigDir"/> on the first start).</summary>
    public const string DefaultsFolder = "Defaults";


    public string ConfigFile => Path.Combine(ConfigDir, "config.json");

    /// <summary>The German vocabulary (vocabulary.json).</summary>
    public string VocabularyFile => VocabularyFileFor(Vocabulary.German);

    /// <summary>The vocabulary of a tag language (vocabulary.json, vocabulary.en.json).</summary>
    public string VocabularyFileFor(string language) => Path.Combine(ConfigDir, Vocabulary.FileName(language));

    /// <summary>Folders of this program: never scanned for media.</summary>
    public IReadOnlyList<string> OwnFolders =>
        [.. new[] { AppDir, ConfigDir, DataDir, ModelsDir }.OfType<string>().Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)];

    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "medientagger");

    /// <summary>Where Ollama keeps its models when nothing else is chosen (OLLAMA_MODELS, else %USERPROFILE%\.ollama\models).</summary>
    public static string OllamaDefaultModelsDir =>
        Env("OLLAMA_MODELS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");

    public string EffectiveModelsDir => ModelsDir ?? OllamaDefaultModelsDir;

    /// <summary>The places the pointer file names, else the defaults (public edition: no switch, no project folder).</summary>
    public static AppLocations Resolve(string appDir)
    {
        appDir = Path.GetFullPath(appDir);
        var pointer = ReadPointer(appDir);
        var data = DataDirFor(appDir);
        return new AppLocations(appDir, PointerPath(pointer, appDir, "configDir") ?? data, data, PointerPath(pointer, appDir, "modelsDir"));
    }

    /// <summary>A place named in the pointer file (relative = to the program folder); null if not named.</summary>
    private static string? PointerPath(JsonObject? pointer, string appDir, string key) =>
        pointer?[key]?.GetValue<string>() is { Length: > 0 } v ? Path.GetFullPath(Path.Combine(appDir, v)) : null;

    /// <summary>The local data folder the pointer file names (relative = to the program folder), else the default (ignores the test switch).</summary>
    public static string DataDirFor(string appDir) =>
        ReadPointer(appDir)?["dataDir"]?.GetValue<string>() is { Length: > 0 } d ? Path.GetFullPath(Path.Combine(appDir, d)) : DefaultDataDir;


    /// <summary>
    /// First start (or a new settings folder): copies the shipped default config.json and the vocabularies of both tag
    /// languages into <see cref="ConfigDir"/> where they are missing. Never overwrites. A config.json created here gets
    /// the tag language <paramref name="tagLanguage"/> (the window language of the first start),
    /// so a later change of the window language never changes the tags, and names on all image types (an existing
    /// config.json without the setting keeps it off). Returns the files that were created.
    /// </summary>
    public IReadOnlyList<string> EnsureConfig(string tagLanguage)
    {
        var created = new List<string>();
        Directory.CreateDirectory(ConfigDir);
        foreach (var name in ConfigItems)
        {
            var target = Path.Combine(ConfigDir, name);
            var source = Path.Combine(AppDir, DefaultsFolder, name);
            if (!File.Exists(target) && File.Exists(source))
            {
                File.Copy(source, target);
                created.Add(target);
            }
        }
        if (created.Contains(ConfigFile))
        {
            AnalysisSettings.Save(ConfigFile, AppConfig.Load(ConfigFile).Analysis with { TagLanguage = tagLanguage, NamesOnAllTypes = true });
        }
        return created;
    }

    // ---- pointer file (medientagger.local.json next to the program) -------------------------------------------

    public static string PointerFile(string appDir) => Path.Combine(appDir, PointerFileName);

    public static JsonObject? ReadPointer(string appDir)
    {
        var file = PointerFile(appDir);
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        }
        catch (JsonException)
        {
            return null; // a broken pointer falls back to the defaults (the setup page shows where things are)
        }
    }

    /// <summary>The pointer file names a storage place of its own (settings, local data or AI models moved by the user).</summary>
    public static bool NamesPlaces(JsonObject? file) =>
        file is not null && PlaceKeys.Any(key => file[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0);

    private static readonly string[] PlaceKeys = ["configDir", "dataDir", "modelsDir"];

    /// <summary>A storage place of this program was moved (<see cref="NamesPlaces"/>).</summary>
    public bool PlacesChanged => NamesPlaces(ReadPointer(AppDir));

    /// <summary>Sets (or with null removes) keys of the pointer file; other keys are kept. Written atomically.</summary>
    public static void WritePointer(string appDir, IReadOnlyDictionary<string, string?> values)
    {
        var obj = ReadPointer(appDir) ?? [];
        foreach (var (key, value) in values)
        {
            if (value is null)
            {
                obj.Remove(key);
            }
            else
            {
                obj[key] = value;
            }
        }
        var file = PointerFile(appDir);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, file, overwrite: true);
    }

    // ---- validation of a new place ----------------------------------------------------------------------------

    /// <summary>
    /// Why <paramref name="dir"/> cannot be used for <paramref name="what"/>, or null. Local data must not be inside a
    /// synced folder (Nextcloud sync folders of any account, OneDrive); every place must be an absolute local path the
    /// program can write to.
    /// </summary>
    public static string? Problem(string dir, Place what, IEnumerable<string> syncFolders)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))
        {
            return Strings.Places_FullPath;
        }
        if (dir.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return Strings.Places_Network;
        }
        var full = Path.GetFullPath(dir);
        if (what == Place.Data)
        {
            if (SyncedFolderOf(full, syncFolders) is { } synced)
            {
                return L10n.Text(nameof(Strings.Places_Synced), synced);
            }
        }
        try
        {
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, $".medientagger-write-test-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Strings.Places_NotWritable;
        }
        return null;
    }

    public static bool IsInside(string path, string folder)
    {
        var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var f = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] OneDriveVariables = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];

    private static IEnumerable<string> OneDriveFolders() => OneDriveVariables.Select(Env).OfType<string>();

    /// <summary>The synced folder (Nextcloud of any account, OneDrive) that contains <paramref name="dir"/>, or null.</summary>
    public static string? SyncedFolderOf(string dir, IEnumerable<string> syncFolders) =>
        syncFolders.Concat(OneDriveFolders()).FirstOrDefault(s => IsInside(dir, s));

    // ---- settings folder ---------------------------------------------------------------------------------------

    /// <summary>The new settings folder already has settings (e.g. synced from another PC).</summary>
    public static bool HasConfig(string dir) => ConfigItems.Any(name => File.Exists(Path.Combine(dir, name)));

    /// <summary>
    /// Switches the settings folder. <paramref name="useExisting"/>: keep what is already there (another PC's settings);
    /// otherwise the current config.json and vocabularies are copied over (existing ones kept as *.bak-yyyyMMddHHmmss).
    /// </summary>
    public void ChangeConfigDir(string newDir, bool useExisting, DateTimeOffset now)
    {
        newDir = Path.GetFullPath(newDir);
        Directory.CreateDirectory(newDir);
        if (!useExisting && !string.Equals(newDir, Path.GetFullPath(ConfigDir), StringComparison.OrdinalIgnoreCase))
        {
            foreach (var name in ConfigItems)
            {
                var src = Path.Combine(ConfigDir, name);
                var dst = Path.Combine(newDir, name);
                if (!File.Exists(src))
                {
                    continue;
                }
                if (File.Exists(dst))
                {
                    File.Move(dst, $"{dst}.bak-{now.ToLocalTime():yyyyMMddHHmmss}");
                }
                File.Copy(src, dst);
            }
        }
        WritePointer(AppDir, new Dictionary<string, string?> { ["configDir"] = newDir });
    }

    // ---- models folder ---------------------------------------------------------------------------------------

    /// <summary>Ollama's model store: these two folders.</summary>
    public static readonly string[] ModelItems = ["manifests", "blobs"];

    public static bool HasModels(string dir) => Directory.Exists(Path.Combine(dir, "blobs"));

    /// <summary>Size of the models in a folder (bytes), for the question "move X GB?".</summary>
    public static long ModelsSize(string dir) =>
        !Directory.Exists(Path.Combine(dir, "blobs")) ? 0
            : new DirectoryInfo(Path.Combine(dir, "blobs")).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    /// <summary>
    /// Moves the models from <paramref name="from"/> to <paramref name="to"/> (Ollama must not use them meanwhile).
    /// Refused if the target already has models - then the folder is simply used as it is.
    /// </summary>
    public static void MoveModels(string from, string to, IProgress<long>? bytes = null)
    {
        if (HasModels(to))
        {
            throw new PlaceException(LocalText.Of(nameof(Strings.Places_ModelsThere)));
        }
        Directory.CreateDirectory(to);
        foreach (var item in ModelItems)
        {
            var src = Path.Combine(from, item);
            if (Directory.Exists(src))
            {
                MoveItem(src, Path.Combine(to, item), bytes);
            }
        }
    }

    /// <summary>Records the models folder (null = Ollama's default).</summary>
    public static void SetModelsDir(string appDir, string? dir) =>
        WritePointer(appDir, new Dictionary<string, string?> { ["modelsDir"] = dir is null ? null : Path.GetFullPath(dir) });

    // ---- moving the local data (done at the next start, before anything opens the database) --------------------

    /// <summary>
    /// The program's own items in the data folder (other things there, e.g. the program itself, stay). Of the folder
    /// <see cref="LogsFolder"/> only the own log files (<see cref="IsOwnLogFile"/>) are the program's, of
    /// <see cref="BackupFolder"/> only the catalog copies (<see cref="Catalog.IsOwnBackupFile"/>): the data folder can be
    /// any folder, and such a folder there may be the user's.
    /// </summary>
    public static readonly string[] DataItems = ["medientagger.db", "medientagger.db-wal", "medientagger.db-shm", LogsFolder, BackupFolder, "settings.json"];

    public const string LogsFolder = "logs";

    /// <summary>Copies of the catalog made before schema changes (<see cref="Catalog.Open"/>).</summary>
    public const string BackupFolder = "backup";

    /// <summary>A daily log file of <see cref="AppLog"/> ("medientagger-yyyy-MM-dd.log").</summary>
    public static bool IsOwnLogFile(string fileName) => OwnLogFileName().IsMatch(fileName);

    /// <summary>Whether a file in the own folder <paramref name="folder"/> (<see cref="LogsFolder"/> or <see cref="BackupFolder"/>) is the program's.</summary>
    public static bool IsOwnFileIn(string folder, string fileName) => folder switch
    {
        LogsFolder => IsOwnLogFile(fileName),
        BackupFolder => Catalog.IsOwnBackupFile(fileName),
        _ => false,
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"\Amedientagger-\d{4}-\d{2}-\d{2}\.log\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex OwnLogFileName();

    /// <summary>
    /// A folder that already holds something, but no data of this program: choosing it as the data folder needs the
    /// user's confirmation. A missing or empty folder, or one with a database, does not.
    /// </summary>
    public static bool IsForeignNonEmptyFolder(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any() && !File.Exists(Path.Combine(dir, "medientagger.db"));

    /// <summary>Settings + vocabulary (moved with the data when they have no place of their own).</summary>
    public static readonly string[] ConfigItems = ["config.json", .. Vocabulary.Languages.Select(Vocabulary.FileName)];

    /// <summary>
    /// Plans a move of the local data: the pointer gets the new folder and remembers the old one; the move itself runs
    /// at the next start (<see cref="CompletePendingMove"/>). Refused if the target already contains a database.
    /// </summary>
    public static void ScheduleDataMove(string appDir, string from, string to)
    {
        if (File.Exists(Path.Combine(to, "medientagger.db")))
        {
            throw new PlaceException(LocalText.Of(nameof(Strings.Places_DatabaseThere)));
        }
        WritePointer(appDir, new Dictionary<string, string?> { ["dataDir"] = Path.GetFullPath(to), ["moveDataFrom"] = Path.GetFullPath(from) });
    }

    /// <summary>
    /// Completes a planned data move (call once at startup, before the log or database is used). Moves only
    /// <see cref="DataItems"/>; never overwrites. Returns a message for the log, or null if nothing was planned.
    /// If moving fails before the database is at the new place, the pointer goes back to the old place (the data stays
    /// there, the move is no longer planned) - the program must never start with an empty database at the new place.
    /// If it fails later, the plan stays and the next start moves the rest. Either way the exception is rethrown: the
    /// caller must not go on in this process (it already resolved its paths).
    /// </summary>
    public static string? CompletePendingMove(string appDir)
    {
        var pointer = ReadPointer(appDir);
        var from = pointer?["moveDataFrom"]?.GetValue<string>();
        var to = pointer?["dataDir"]?.GetValue<string>();
        if (from is null || to is null)
        {
            return null;
        }
        var moved = new List<string>();
        var kept = new List<string>();
        // settings without a place of their own live in the data folder (default) and move with it
        var items = pointer?.ContainsKey("configDir") == true ? DataItems : [.. DataItems, .. ConfigItems];
        try
        {
            Directory.CreateDirectory(to);
            foreach (var item in items)
            {
                var src = Path.Combine(from, item);
                var dst = Path.Combine(to, item);
                if (!File.Exists(src) && !Directory.Exists(src))
                {
                    continue;
                }
                // a logs folder already at the new place (perhaps the user's) and any backup folder (copies made by hand
                // may lie there): only our own files move
                if (((item == LogsFolder && Directory.Exists(dst)) || item == BackupFolder) && Directory.Exists(src) && !IsLink(src))
                {
                    var (filesMoved, filesKept) = MoveOwnFiles(item, src, dst);
                    if (filesMoved > 0)
                    {
                        moved.Add($"{item} ({filesMoved} files)");
                    }
                    if (filesKept > 0)
                    {
                        kept.Add($"{item} ({filesKept} files)");
                    }
                    continue;
                }
                if (File.Exists(dst) || Directory.Exists(dst))
                {
                    kept.Add(item); // never overwrite - stays at the old place
                    continue;
                }
                MoveItem(src, dst);
                moved.Add(item);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(Path.Combine(to, "medientagger.db")) && File.Exists(Path.Combine(from, "medientagger.db")))
            {
                WritePointer(appDir, new Dictionary<string, string?> { ["dataDir"] = from, ["moveDataFrom"] = null });
            }
            throw;
        }
        WritePointer(appDir, new Dictionary<string, string?> { ["moveDataFrom"] = null });
        return $"Local data moved from {from} to {to}: {(moved.Count == 0 ? "nothing" : string.Join(", ", moved))}" +
               (kept.Count > 0 ? $"; left at the old place (already present at the new one): {string.Join(", ", kept)}" : "");
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    /// <summary>
    /// Moves the own files (<see cref="IsOwnFileIn"/>) of the folder <paramref name="src"/> into <paramref name="dst"/>
    /// (created if needed; never overwrites); the old folder goes when empty.
    /// </summary>
    private static (int Moved, int Kept) MoveOwnFiles(string folder, string src, string dst)
    {
        int moved = 0, kept = 0;
        var own = Directory.EnumerateFiles(src).Where(f => IsOwnFileIn(folder, Path.GetFileName(f))).ToList();
        if (own.Count > 0)
        {
            Directory.CreateDirectory(dst);
        }
        foreach (var file in own)
        {
            var target = Path.Combine(dst, Path.GetFileName(file));
            if (File.Exists(target))
            {
                kept++;
                continue;
            }
            File.Move(file, target);
            moved++;
        }
        if (!Directory.EnumerateFileSystemEntries(src).Any())
        {
            Directory.Delete(src);
        }
        return (moved, kept);
    }

    /// <summary>Moves a file or folder, also across drives (copy, then delete).</summary>
    public static void MoveItem(string src, string dst, IProgress<long>? bytes = null)
    {
        var sameRoot = string.Equals(Path.GetPathRoot(Path.GetFullPath(src)), Path.GetPathRoot(Path.GetFullPath(dst)), StringComparison.OrdinalIgnoreCase);
        if (File.Exists(src))
        {
            File.Move(src, dst); // File.Move copies across volumes itself
            bytes?.Report(new FileInfo(dst).Length);
            return;
        }
        if (sameRoot)
        {
            Directory.Move(src, dst);
            return;
        }
        CopyDirectory(src, dst, bytes);
        Directory.Delete(src, recursive: true);
    }

    private static void CopyDirectory(string src, string dst, IProgress<long>? bytes)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.EnumerateFiles(src))
        {
            var target = Path.Combine(dst, Path.GetFileName(f));
            File.Copy(f, target);
            bytes?.Report(new FileInfo(target).Length);
        }
        foreach (var d in Directory.EnumerateDirectories(src))
        {
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
            {
                continue; // never follow links out of the folder
            }
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)), bytes);
        }
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v && !string.IsNullOrWhiteSpace(v) ? v : null;
}

/// <summary>The three selectable places.</summary>
public enum Place
{
    Config,
    Data,
    Models,
}

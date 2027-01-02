using Microsoft.Data.Sqlite;
using Medientagger.Core.Texts;

namespace Medientagger.Core;

public enum FileStatus
{
    Pending,
    Done,
    Error,
    Skipped,
    Missing,
}

public sealed record ScanSummary(int New, int Changed, int Unchanged, int Restored, int Missing)
{
    public int Seen => New + Changed + Unchanged + Restored;
}

public sealed record FileResult(string? ImageType, IReadOnlyList<string> Tags, long DurationMs, string? Text);

public sealed record CatalogFile(long Id, string RemotePath, MediaKind Kind, long Size, long MtimeUnixMs, long? FileId, FileStatus Status, string? StatusDetail);

/// <summary>A missing row and a new row that may be the same file renamed or moved (see <see cref="Catalog.MoveCandidates"/>).</summary>
public sealed record MoveCandidate(long OldId, string OldPath, IReadOnlySet<long> ServerIds, long NewId, string NewPath);

/// <summary>The copy <see cref="Catalog.Open"/> made before a schema change, and older copies it removed to keep the last few.</summary>
public sealed record CatalogBackup(string Path, int FromVersion, IReadOnlyList<string> Removed);

/// <summary>The catalog could not be copied before a schema change; it was left as it was (an <see cref="IOException"/>,
/// so every place that cannot read the catalog reports it).</summary>
public sealed class CatalogBackupException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Local SQLite database (live in %LOCALAPPDATA%\medientagger, never in the synced folder): which media exist,
/// whether they still need analysis, analysis results, review marks and what was uploaded. Files are keyed by server path so the catalog is
/// independent of local drive letters. All SQL is parameterised.
/// </summary>
public sealed partial class Catalog : IDisposable
{
    private static readonly string[] Migrations =
    [
        // v1
        """
        CREATE TABLE files(
            id INTEGER PRIMARY KEY,
            remote_path TEXT NOT NULL UNIQUE,
            kind TEXT NOT NULL CHECK(kind IN ('image','gif','video')),
            size INTEGER NOT NULL,
            mtime_ms INTEGER NOT NULL,
            file_id INTEGER,
            status TEXT NOT NULL CHECK(status IN ('pending','done','error','skipped','missing')),
            status_detail TEXT,
            first_seen INTEGER NOT NULL,
            last_seen INTEGER NOT NULL,
            analyzed_at INTEGER,
            analyzed_size INTEGER,
            analyzed_mtime_ms INTEGER
        );
        CREATE INDEX ix_files_status ON files(status);
        """,
        // v2: analysis results (latest per file), every checked candidate, unknown names, fixed trial sample
        """
        CREATE TABLE analyses(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            pipeline TEXT NOT NULL,
            analyzed_at INTEGER NOT NULL,
            image_type TEXT,
            image_type_p REAL,
            frames INTEGER NOT NULL,
            duration_ms INTEGER NOT NULL
        );
        CREATE TABLE candidates(
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            ord INTEGER NOT NULL,
            tag TEXT NOT NULL,
            kind TEXT NOT NULL CHECK(kind IN ('type','content','franchise','celebrity')),
            p_verify REAL,
            p_cross REAL,
            accepted INTEGER NOT NULL CHECK(accepted IN (0,1)),
            reason TEXT,
            PRIMARY KEY(file, tag)
        );
        CREATE INDEX ix_candidates_tag ON candidates(tag) WHERE accepted = 1;
        CREATE TABLE unknown_names(
            name TEXT NOT NULL,
            kind TEXT NOT NULL CHECK(kind IN ('franchise','celebrity')),
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            seen_at INTEGER NOT NULL,
            PRIMARY KEY(name, kind, file)
        );
        CREATE TABLE trial(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            grp TEXT NOT NULL CHECK(grp IN ('meme','photo','video')),
            added_at INTEGER NOT NULL
        );
        """,
        // v3: meme topics/templates as candidate kinds, OCR text per analysis. SQLite cannot change CHECK constraints:
        // the two tables are rebuilt and their rows copied.
        """
        ALTER TABLE analyses ADD COLUMN text TEXT;
        CREATE TABLE candidates_v3(
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            ord INTEGER NOT NULL,
            tag TEXT NOT NULL,
            kind TEXT NOT NULL CHECK(kind IN ('type','content','franchise','celebrity','topic','template')),
            p_verify REAL,
            p_cross REAL,
            accepted INTEGER NOT NULL CHECK(accepted IN (0,1)),
            reason TEXT,
            PRIMARY KEY(file, tag)
        );
        INSERT INTO candidates_v3 SELECT file, ord, tag, kind, p_verify, p_cross, accepted, reason FROM candidates;
        DROP TABLE candidates;
        ALTER TABLE candidates_v3 RENAME TO candidates;
        CREATE INDEX ix_candidates_tag ON candidates(tag) WHERE accepted = 1;
        CREATE TABLE unknown_names_v3(
            name TEXT NOT NULL,
            kind TEXT NOT NULL CHECK(kind IN ('franchise','celebrity','template')),
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            seen_at INTEGER NOT NULL,
            PRIMARY KEY(name, kind, file)
        );
        INSERT INTO unknown_names_v3 SELECT name, kind, file, seen_at FROM unknown_names;
        DROP TABLE unknown_names;
        ALTER TABLE unknown_names_v3 RENAME TO unknown_names;
        """,
        // v4: the user's review in the window. review_files = "I have looked at this file" (valid only if newer than the
        // analysis); review_marks = tags the user marked wrong. Marks are kept across re-analyses: a tag the user rejected
        // for a file stays rejected (it must never be uploaded for that file).
        """
        CREATE TABLE review_files(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            pipeline TEXT NOT NULL,
            reviewed_at INTEGER NOT NULL
        );
        CREATE TABLE review_marks(
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            tag TEXT NOT NULL,
            marked_at INTEGER NOT NULL,
            PRIMARY KEY(file, tag)
        );
        """,
        // v5: tags the user says are missing (for tuning the recall; later uploadable as manual tags). Not part of the
        // error rate.
        """
        CREATE TABLE review_missing(
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            tag TEXT NOT NULL,
            added_at INTEGER NOT NULL,
            PRIMARY KEY(file, tag)
        );
        """,
        // v6: which accepted tags the user saw when reviewing (one per line). After a new analysis the file stays reviewed
        // if it got no tag the user has not seen. Reviews that are still valid get their current tags as seen.
        """
        ALTER TABLE review_files ADD COLUMN seen_tags TEXT;
        UPDATE review_files SET seen_tags = (
            SELECT group_concat(c.tag, char(10)) FROM candidates c WHERE c.file = review_files.file AND c.accepted = 1)
        WHERE reviewed_at >= (SELECT a.analyzed_at FROM analyses a WHERE a.file = review_files.file);
        """,
        // v7: trial rounds. A fresh sample (files never sampled before) measures the error rate honestly after tuning on
        // the earlier one. Existing rows are round 1; the review view and the upload gate look at the latest round.
        """
        ALTER TABLE trial ADD COLUMN round INTEGER NOT NULL DEFAULT 1;
        """,
        // v8: tags this program put on the server. Only these may ever be removed by it (manual tags of the user never).
        // gone_at: the tag vanished from the server although we did not remove it -> the user deleted it; never upload
        // it again for this file.
        """
        CREATE TABLE uploads(
            file INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            tag TEXT NOT NULL,
            source TEXT NOT NULL CHECK(source IN ('ai','manual')),
            file_id INTEGER NOT NULL,
            uploaded_at INTEGER NOT NULL,
            gone_at INTEGER,
            PRIMARY KEY(file, tag)
        );
        """,
        // v9: targeted re-analysis. The pipeline version no longer contains the vocabulary version ("p5-v5" -> "p5"):
        // each analysis records the vocabulary it used (fingerprint of its terms, see VocabularyChanges; old rows get
        // "v<version>"), and a vocabulary change queues only the files it can plausibly affect (table reanalyse).
        """
        ALTER TABLE analyses ADD COLUMN vocab TEXT;
        UPDATE analyses SET vocab = 'v' || substr(pipeline, instr(pipeline, '-v') + 2), pipeline = substr(pipeline, 1, instr(pipeline, '-v') - 1)
            WHERE instr(pipeline, '-v') > 0;
        UPDATE review_files SET pipeline = substr(pipeline, 1, instr(pipeline, '-v') - 1) WHERE instr(pipeline, '-v') > 0;
        CREATE TABLE vocab_snapshots(
            hash TEXT PRIMARY KEY,
            terms TEXT NOT NULL,
            first_seen INTEGER NOT NULL
        );
        CREATE TABLE reanalyse(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            reason TEXT NOT NULL,
            added_at INTEGER NOT NULL
        );
        """,
        // v10: "start anyway" (solution assistant step 4): the user releases a fully reviewed trial
        // round although its error rate is not below 2 %. Stored with the measured numbers; valid only while the round
        // stays fully reviewed and its rate does not get worse.
        """
        CREATE TABLE gate_override(
            round INTEGER PRIMARY KEY,
            error_rate REAL NOT NULL,
            tags INTEGER NOT NULL,
            wrong INTEGER NOT NULL,
            at INTEGER NOT NULL
        );
        """,
        // v11: image texts this program put on the server (server app 0.4.0+, private text search), one per file: the
        // hash of the text as sent, so an unchanged text is not sent again and "remove all" knows what is there.
        """
        CREATE TABLE text_uploads(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            file_id INTEGER NOT NULL,
            hash TEXT NOT NULL,
            uploaded_at INTEGER NOT NULL
        );
        """,
        // v12: failed attempts per file: after MaxAttempts failures with the same pipeline a
        // file is left out until it changes, the pipeline changes or the user asks to try again. attempts_pipeline is the
        // pipeline of those attempts - a new pipeline starts counting anew without resetting anything elsewhere.
        """
        ALTER TABLE files ADD COLUMN attempts INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE files ADD COLUMN attempts_pipeline TEXT;
        """,
        // v13: RAW review rounds: a round of only RAW files (grp 'raw') decides whether RAW files
        // join the full run; the main release keeps looking at the latest other round. SQLite cannot change a CHECK
        // constraint: the table is rebuilt and its rows copied.
        """
        CREATE TABLE trial_v13(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            grp TEXT NOT NULL CHECK(grp IN ('meme','photo','video','raw')),
            added_at INTEGER NOT NULL,
            round INTEGER NOT NULL DEFAULT 1
        );
        INSERT INTO trial_v13(file, grp, added_at, round) SELECT file, grp, added_at, round FROM trial;
        DROP TABLE trial;
        ALTER TABLE trial_v13 RENAME TO trial;
        """,
        // v14: the vocabulary last applied per tag language. A term of it that is
        // missing from vocabulary.json (sync conflict with an older copy, editing mistake) holds every change back until
        // the user accepts the removal or adds the terms back - the fingerprint alone cannot tell, because an older copy
        // has a fingerprint seen before. Empty after the migration: the first check records the vocabulary in effect.
        """
        CREATE TABLE vocab_applied(
            language TEXT PRIMARY KEY,
            hash TEXT NOT NULL,
            at INTEGER NOT NULL
        );
        """,
        // v15: the release a full run started with, per trial round: a sample file analysed again after it with the
        // same pipeline (targeted re-analysis after newly
        // approved names) no longer revokes the release. Empty after the migration: the next full run records it.
        """
        CREATE TABLE releases(
            round INTEGER PRIMARY KEY,
            pipeline TEXT NOT NULL,
            released_at INTEGER NOT NULL
        );
        """,
        // v16: the models a file was FIRST reviewed with: the models'
        // part of the pipeline ("-m" + 8 hex digits, "" = the measured pair). After a change of the models only a sample
        // of files never reviewed before releases them - a trial run over the old sample is not enough. Existing reviews
        // get the models' part of their pipeline (frozen here; the same rule as ModelIdentity.PartOf).
        """
        ALTER TABLE review_files ADD COLUMN first_models TEXT NOT NULL DEFAULT '';
        UPDATE review_files SET first_models = substr(pipeline, -10)
            WHERE pipeline GLOB '*-m[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]';
        """,
        // v17: files the user went through with the review view's option "all analysed files". Kept
        // apart from review_files on purpose: going through them is no review of a trial round - it never counts in the
        // measured error rate, never makes a sample file "reviewed" and records no models of a first review.
        // Valid only if newer than the file's analysis, like a review. Marks and missing tags stay in their tables.
        """
        CREATE TABLE checked_files(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            checked_at INTEGER NOT NULL
        );
        """,
        // v18: one sentence per file (DescriptionStep), apart from the tag analysis so either can be made again alone.
        // descriptions: the sentence ('' = none, e.g. an own video), its variant, the image type it was chosen for, the
        // version of the step, the file it was made of (size, mtime) and how long the model took (ms, for estimates).
        // review_descriptions: the sentence the user saw in the review and whether it is wrong (another sentence later
        // makes the review void). description_uploads: like text_uploads. description_releases: the release of the
        // sentences per trial round, apart from the tags'. description_failures: failed attempts at a file's sentence
        // with one version of the step and the file as it was (a changed file or another version starts anew); after
        // MaxAttempts the file gets no sentence until then or until the user asks to try again.
        """
        CREATE TABLE descriptions(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            text TEXT NOT NULL,
            variant TEXT NOT NULL CHECK(variant IN ('none','plain','meme')),
            image_type TEXT,
            version TEXT NOT NULL,
            described_at INTEGER NOT NULL,
            size INTEGER NOT NULL,
            mtime_ms INTEGER NOT NULL,
            duration_ms INTEGER
        );
        CREATE TABLE review_descriptions(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            text TEXT NOT NULL,
            wrong INTEGER NOT NULL CHECK(wrong IN (0,1)),
            reviewed_at INTEGER NOT NULL
        );
        CREATE TABLE description_uploads(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            file_id INTEGER NOT NULL,
            hash TEXT NOT NULL,
            uploaded_at INTEGER NOT NULL
        );
        CREATE TABLE description_releases(
            round INTEGER PRIMARY KEY,
            version TEXT NOT NULL,
            released_at INTEGER NOT NULL
        );
        CREATE TABLE description_failures(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            version TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            size INTEGER NOT NULL,
            mtime_ms INTEGER NOT NULL
        );
        """,
        // v19: the user's own sentence per file (OwnDescription): it goes to the server as the user's own, no sentence of
        // the models replaces it, and the sentence step leaves its file out (files of a sample excepted, their sentences
        // are measured). description_uploads.source: whose sentence the server holds from us ('ai' = the models').
        """
        CREATE TABLE own_descriptions(
            file INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE,
            text TEXT NOT NULL,
            written_at INTEGER NOT NULL
        );
        ALTER TABLE description_uploads ADD COLUMN source TEXT NOT NULL DEFAULT 'ai' CHECK(source IN ('ai','manual'));
        """,
    ];

    /// <summary>A file that failed this often with the current pipeline is left out of runs.</summary>
    public const int MaxAttempts = 3;

    private readonly SqliteConnection _db;

    private Catalog(SqliteConnection db) => _db = db;

    public static int SchemaVersion => Migrations.Length;

    /// <summary>How many catalog copies made before schema changes stay in <see cref="AppLocations.BackupFolder"/>.</summary>
    public const int KeptBackups = 3;

    /// <summary>The copy this open made before it changed the schema; null if the schema did not change (or the catalog is new).</summary>
    public CatalogBackup? Backup { get; private init; }

    /// <summary>
    /// Opens (creates) the catalog and brings it to this program's schema. Before an existing catalog's schema changes,
    /// a checked copy of it goes to <see cref="AppLocations.BackupFolder"/> next to it (<see cref="Backup"/>; the last
    /// <see cref="KeptBackups"/> copies stay) - without that copy nothing is migrated (<see cref="CatalogBackupException"/>).
    /// </summary>
    public static Catalog Open(string path) => Open(path, backup: true);

    private static Catalog Open(string path, bool backup)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        var db = new SqliteConnection(cs);
        db.Open();
        try
        {
            Exec(db, "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
            var made = Migrate(db, backup ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, AppLocations.BackupFolder) : null);
            return new Catalog(db) { Backup = made };
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    /// <summary>The private copy this catalog works on (<see cref="OpenCopy"/>), deleted when it is disposed.</summary>
    private string? _copy;

    internal string? CopyPath => _copy;

    /// <summary>
    /// A private copy of the catalog at <paramref name="path"/>, for tools that only read (probes opened the
    /// real catalog and migrated it - without the backup made before a new schema is published). The original is read
    /// through SQLite's backup with read-only access, so it is neither migrated nor written and the Medientagger may keep
    /// running; the copy is brought to this program's schema and deleted when the catalog is disposed.
    /// </summary>
    public static Catalog OpenCopy(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("no catalog to copy", path);
        }
        var copy = Path.Combine(Path.GetTempPath(), $"medientagger-catalog-copy-{Guid.NewGuid():N}.db");
        try
        {
            using (var src = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                src.Open();
                dst.Open();
                src.BackupDatabase(dst);
            }
            var catalog = Open(copy, backup: false); // a temporary copy: nothing to keep
            catalog._copy = copy;
            return catalog;
        }
        catch
        {
            DeleteCopy(copy);
            throw;
        }
    }

    private static void DeleteCopy(string copy)
    {
        foreach (var f in new[] { copy, copy + "-wal", copy + "-shm" })
        {
            File.Delete(f);
        }
    }

    public void Dispose()
    {
        _db.Dispose();
        if (_copy is not null)
        {
            DeleteCopy(_copy);
        }
    }

    /// <summary>Tests only: creates a database at an older schema version (to test migrations with real rows).</summary>
    internal static void CreateAtVersion(string path, int version)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        using var db = new SqliteConnection(cs);
        db.Open();
        for (var v = 0; v < version; v++)
        {
            Exec(db, Migrations[v]);
            Exec(db, $"PRAGMA user_version = {v + 1}");
        }
    }

    /// <summary>Brings the schema up to date; with <paramref name="backupDir"/> an existing catalog is copied there first.</summary>
    private static CatalogBackup? Migrate(SqliteConnection db, string? backupDir)
    {
        var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version"), System.Globalization.CultureInfo.InvariantCulture);
        if (version > Migrations.Length)
        {
            var copy = backupDir is null ? null : LatestBackup(backupDir, Migrations.Length);
            throw new InvalidOperationException($"Database schema v{version} is newer than this program (v{Migrations.Length})" +
                (copy is null ? "" : $"; the catalog as it was before its last schema change: {copy}"));
        }
        CatalogBackup? made = null;
        if (version > 0 && version < Migrations.Length && backupDir is not null)
        {
            made = BackUp(db, backupDir, version);
        }
        for (var v = version; v < Migrations.Length; v++)
        {
            using var tx = db.BeginTransaction();
            Exec(db, Migrations[v], tx);
            Exec(db, $"PRAGMA user_version = {v + 1}", tx); // integer from our own loop, not user input
            tx.Commit();
        }
        return made;
    }

    // ---- copies before schema changes -------------------------------------------------------------------------------

    /// <summary>"medientagger-v16-2026-12-03_101500.db" (schema version of the copy, local time; "-2" etc. if that name was taken).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\Amedientagger-v(\d{1,4})-(\d{4}-\d{2}-\d{2}_\d{6})(?:-(\d{1,3}))?\.db\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BackupName();

    /// <summary>A copy of the catalog this program made before a schema change (only these are its own in the backup folder).</summary>
    public static bool IsOwnBackupFile(string fileName) => BackupName().IsMatch(fileName);

    /// <summary>The own copies in <paramref name="dir"/>, oldest first (by the time in the name, then the number).</summary>
    private static List<(string Path, int Version)> OwnBackups(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return [];
        }
        return [.. Directory.EnumerateFiles(dir)
            .Select(f => (Path: f, Match: BackupName().Match(System.IO.Path.GetFileName(f))))
            .Where(x => x.Match.Success)
            .OrderBy(x => x.Match.Groups[2].Value, StringComparer.Ordinal)
            .ThenBy(x => x.Match.Groups[3].Success ? int.Parse(x.Match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : 1)
            .Select(x => (x.Path, int.Parse(x.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)))];
    }

    /// <summary>The newest own copy this program can open (schema not newer than <paramref name="maxVersion"/>), or null.</summary>
    private static string? LatestBackup(string dir, int maxVersion)
    {
        try
        {
            return OwnBackups(dir).LastOrDefault(b => b.Version <= maxVersion).Path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // only a hint in a message
        }
    }

    /// <summary>
    /// Copies the open catalog (with what is still in its WAL) through SQLite's backup into a new file in
    /// <paramref name="dir"/>, as one self-contained file, and checks the copy; then removes own copies beyond
    /// <see cref="KeptBackups"/>. Never overwrites a file. Throws <see cref="CatalogBackupException"/> if the copy fails.
    /// </summary>
    private static CatalogBackup BackUp(SqliteConnection db, string dir, int version)
    {
        string? target = null;
        string? partial = null;
        try
        {
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            target = Path.Combine(dir, $"medientagger-v{version}-{stamp}.db");
            for (var n = 2; File.Exists(target); n++)
            {
                target = Path.Combine(dir, $"medientagger-v{version}-{stamp}-{n}.db");
            }
            // written under a name that is not an own copy's, renamed only after the check
            partial = $"{target}.{Guid.NewGuid():N}.partial";
            using (var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = partial, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
            {
                dst.Open();
                db.BackupDatabase(dst);
                Exec(dst, "PRAGMA journal_mode=DELETE");
                var check = Scalar(dst, "PRAGMA quick_check") as string;
                var copied = Convert.ToInt32(Scalar(dst, "PRAGMA user_version"), System.Globalization.CultureInfo.InvariantCulture);
                if (check != "ok" || copied != version)
                {
                    throw new IOException($"the copy does not check out (quick_check {check}, schema v{copied})");
                }
            }
            File.Move(partial, target, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
        {
            if (partial is not null)
            {
                foreach (var f in new[] { partial, partial + "-journal" })
                {
                    try
                    {
                        File.Delete(f);
                    }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    {
                        // a half-written copy that cannot be removed stays under its ".partial" name, never counted as a copy
                    }
                }
            }
            throw new CatalogBackupException($"The catalog could not be copied to {dir} before its schema change from v{version} - it was not changed: {e.Message}", e);
        }
        var removed = new List<string>();
        var own = OwnBackups(dir);
        foreach (var (old, _) in own.Take(Math.Max(0, own.Count - KeptBackups)))
        {
            try
            {
                File.Delete(old);
                removed.Add(old);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // an older copy that cannot be removed stays (then more than KeptBackups are there)
            }
        }
        return new CatalogBackup(target, version, removed);
    }

    /// <summary>
    /// Merges a scan of <paramref name="scopeRemoteDirs"/> into the catalog: new files become pending, changed files
    /// (size or mtime) pending again, files of the scope that were not seen are marked missing (never deleted -
    /// they may come back or have been renamed). Rows of formats switched off in <paramref name="formats"/> (default:
    /// <see cref="FileSettings.Default"/>) are left as they are, like rows of folders outside the scope.
    /// </summary>
    public ScanSummary ApplyScan(IEnumerable<ScannedFile> files, IReadOnlyCollection<string> scopeRemoteDirs, DateTimeOffset now,
        IReadOnlyCollection<string>? excludedRemoteDirs = null, FileSettings? formats = null)
    {
        var known = formats ?? FileSettings.Default;
        var scopes = scopeRemoteDirs.Select(MediaScanner.NormalizeRemote).Distinct().ToList();
        var excluded = (excludedRemoteDirs ?? []).Select(MediaScanner.NormalizeRemote).Distinct().ToList();
        var ts = now.ToUnixTimeMilliseconds();
        using var tx = _db.BeginTransaction();

        var existing = new Dictionary<string, (long Id, long Size, long Mtime, string Status, bool Analyzed)>(StringComparer.Ordinal);
        using (var q = Cmd("SELECT id, remote_path, size, mtime_ms, status, analyzed_at IS NOT NULL FROM files", tx))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                var p = r.GetString(1);
                if (InScope(p, scopes) && !InScope(p, excluded) && known.Knows(p))
                {
                    existing[p] = (r.GetInt64(0), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetBoolean(5));
                }
            }
        }

        using var insert = Cmd("""
            INSERT INTO files(remote_path, kind, size, mtime_ms, status, first_seen, last_seen)
            VALUES ($p, $k, $s, $m, 'pending', $t, $t)
            """, tx, "$p", "$k", "$s", "$m", "$t");
        // a changed (or reappearing) file gets new attempts: what failed may work now
        using var update = Cmd("""
            UPDATE files SET size = $s, mtime_ms = $m, kind = $k, status = $st, status_detail = NULL, last_seen = $t, attempts = 0
            WHERE id = $id
            """, tx, "$s", "$m", "$k", "$st", "$t", "$id");
        using var touch = Cmd("UPDATE files SET last_seen = $t WHERE id = $id", tx, "$t", "$id");

        int added = 0, changed = 0, unchanged = 0, restored = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            if (!known.Knows(f.RemotePath) || !seen.Add(f.RemotePath))
            {
                continue; // a format switched off: its row (if any) stays as it is, see above
            }
            var kind = KindName(f.Kind);
            if (!existing.TryGetValue(f.RemotePath, out var row))
            {
                Run(insert, f.RemotePath, kind, f.Size, f.MtimeUnixMs, ts);
                added++;
            }
            else if (row.Size != f.Size || row.Mtime != f.MtimeUnixMs)
            {
                Run(update, f.Size, f.MtimeUnixMs, kind, "pending", ts, row.Id);
                changed++;
            }
            else if (row.Status == "missing")
            {
                Run(update, f.Size, f.MtimeUnixMs, kind, row.Analyzed ? "done" : "pending", ts, row.Id);
                restored++;
            }
            else
            {
                Run(touch, ts, row.Id);
                unchanged++;
            }
        }

        using var miss = Cmd("UPDATE files SET status = 'missing' WHERE id = $id", tx, "$id");
        var missing = 0;
        foreach (var (path, row) in existing)
        {
            if (!seen.Contains(path) && row.Status != "missing")
            {
                Run(miss, row.Id);
                missing++;
            }
        }
        tx.Commit();
        return new ScanSummary(added, changed, unchanged, restored, missing);
    }

    // ---- renamed / moved files -----------------------------------------------------------------------------------

    /// <summary>
    /// Pairs that may be one file renamed or moved in the sync folder: a missing row whose server file id we know (from
    /// our uploads, image texts or descriptions) and a row that was never analysed, with the same size, modification time and
    /// extension. Only a candidate - <see cref="MovedFiles"/> lets the server confirm it.
    /// </summary>
    public IReadOnlyList<MoveCandidate> MoveCandidates()
    {
        var pairs = new List<(long OldId, string OldPath, long NewId, string NewPath)>();
        using (var q = Cmd("""
            SELECT o.id, o.remote_path, n.id, n.remote_path FROM files n
            JOIN files o ON o.size = n.size AND o.mtime_ms = n.mtime_ms AND o.kind = n.kind AND o.id <> n.id
            WHERE n.status = 'pending' AND n.analyzed_at IS NULL AND o.status = 'missing'
              AND (EXISTS (SELECT 1 FROM uploads u WHERE u.file = o.id) OR EXISTS (SELECT 1 FROM text_uploads t WHERE t.file = o.id)
                   OR EXISTS (SELECT 1 FROM description_uploads d WHERE d.file = o.id))
            ORDER BY n.remote_path, o.remote_path
            """, null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                pairs.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3)));
            }
        }
        var ids = new Dictionary<long, IReadOnlySet<long>>();
        using var known = Cmd("""
            SELECT file_id FROM uploads WHERE file = $f UNION SELECT file_id FROM text_uploads WHERE file = $f
            UNION SELECT file_id FROM description_uploads WHERE file = $f
            """, null, "$f");
        var result = new List<MoveCandidate>();
        foreach (var p in pairs.Where(p => string.Equals(Path.GetExtension(p.OldPath), Path.GetExtension(p.NewPath), StringComparison.OrdinalIgnoreCase)))
        {
            if (!ids.TryGetValue(p.OldId, out var set))
            {
                known.Parameters["$f"].Value = p.OldId;
                var s = new HashSet<long>();
                using (var r = known.ExecuteReader())
                {
                    while (r.Read())
                    {
                        s.Add(r.GetInt64(0));
                    }
                }
                ids[p.OldId] = set = s;
            }
            result.Add(new MoveCandidate(p.OldId, p.OldPath, set, p.NewId, p.NewPath));
        }
        return result;
    }

    /// <summary>Tables with a foreign key on <c>files</c> (read from the schema, so a new table is covered without a code change).</summary>
    public IReadOnlyList<string> TablesReferencingFiles() => [.. ReferencingFiles(null).Select(t => t.Table)];

    private List<(string Table, string Column)> ReferencingFiles(SqliteTransaction? tx)
    {
        var list = new List<(string, string)>();
        using var q = Cmd("""
            SELECT m.name, f."from" FROM sqlite_master m, pragma_foreign_key_list(m.name) f
            WHERE m.type = 'table' AND f."table" = 'files' ORDER BY m.name
            """, tx);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetString(0), r.GetString(1)));
        }
        return list;
    }

    /// <summary>
    /// The file of row <paramref name="oldId"/> (missing) now lives at the path of row <paramref name="newId"/>: the old row
    /// takes over the path and keeps analysis, review and upload records; the new row is dropped. One transaction. False
    /// (nothing changed) when the rows are no longer what <see cref="MoveCandidates"/> found or the new row has data of
    /// its own (e.g. an own tag added on the "Dateien" page meanwhile).
    /// </summary>
    public bool RelinkMoved(long oldId, long newId, DateTimeOffset now)
    {
        using var tx = _db.BeginTransaction();
        string? newPath;
        using (var q = Cmd("""
            SELECT n.remote_path FROM files n JOIN files o ON o.id = $o
            WHERE n.id = $n AND n.status = 'pending' AND n.analyzed_at IS NULL AND o.status = 'missing'
              AND o.size = n.size AND o.mtime_ms = n.mtime_ms AND o.kind = n.kind
            """, tx, "$o", "$n"))
        {
            q.Parameters["$o"].Value = oldId;
            q.Parameters["$n"].Value = newId;
            newPath = q.ExecuteScalar() as string;
        }
        if (newPath is null)
        {
            return false;
        }
        foreach (var (table, column) in ReferencingFiles(tx))
        {
            // names from our own schema (sqlite_master), quoted; the value is a parameter
            using var q = Cmd($"SELECT EXISTS (SELECT 1 FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\" WHERE \"{column.Replace("\"", "\"\"", StringComparison.Ordinal)}\" = $n)", tx, "$n");
            q.Parameters["$n"].Value = newId;
            if (Convert.ToInt64(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
            {
                return false;
            }
        }
        using (var del = Cmd("DELETE FROM files WHERE id = $n", tx, "$n"))
        {
            Run(del, newId);
        }
        using (var up = Cmd("""
            UPDATE files SET remote_path = $p, status = CASE WHEN analyzed_at IS NULL THEN 'pending' ELSE 'done' END, status_detail = NULL,
                last_seen = $t WHERE id = $o
            """, tx, "$p", "$t", "$o"))
        {
            Run(up, newPath, now.ToUnixTimeMilliseconds(), oldId);
        }
        tx.Commit();
        return true;
    }

    public IReadOnlyDictionary<FileStatus, int> CountByStatus()
    {
        var result = Enum.GetValues<FileStatus>().ToDictionary(s => s, _ => 0);
        using var q = Cmd("SELECT status, COUNT(*) FROM files GROUP BY status", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            result[ParseStatus(r.GetString(0))] = r.GetInt32(1);
        }
        return result;
    }

    /// <summary>Counts per (status, kind) - for the overview.</summary>
    public IReadOnlyDictionary<(FileStatus Status, MediaKind Kind), int> CountByStatusAndKind()
    {
        var result = new Dictionary<(FileStatus, MediaKind), int>();
        using var q = Cmd("SELECT status, kind, COUNT(*) FROM files GROUP BY status, kind", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            result[(ParseStatus(r.GetString(0)), ParseKind(r.GetString(1)))] = r.GetInt32(2);
        }
        return result;
    }

    /// <summary>The same, only for the files <paramref name="include"/> keeps (the overview: <see cref="FileFilter.IsPlanned"/>).</summary>
    public IReadOnlyDictionary<(FileStatus Status, MediaKind Kind), int> CountByStatusAndKind(Func<CatalogFile, bool> include) =>
        Files().Where(include).GroupBy(f => (f.Status, f.Kind)).ToDictionary(g => g.Key, g => g.Count());

    public IReadOnlyList<CatalogFile> Files(FileStatus? status = null, int limit = int.MaxValue)
    {
        using var q = status is null
            ? Cmd("SELECT id, remote_path, kind, size, mtime_ms, file_id, status, status_detail FROM files ORDER BY remote_path LIMIT $l", null, "$l")
            : Cmd("SELECT id, remote_path, kind, size, mtime_ms, file_id, status, status_detail FROM files WHERE status = $st ORDER BY remote_path LIMIT $l", null, "$l", "$st");
        q.Parameters["$l"].Value = limit;
        if (status is { } st)
        {
            q.Parameters["$st"].Value = StatusName(st);
        }
        var list = new List<CatalogFile>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add(new CatalogFile(r.GetInt64(0), r.GetString(1), ParseKind(r.GetString(2)), r.GetInt64(3), r.GetInt64(4),
                r.IsDBNull(5) ? null : r.GetInt64(5), ParseStatus(r.GetString(6)), r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return list;
    }

    // ---- analysis results ----------------------------------------------------------------------------------

    /// <summary>Stores the result of one file atomically (replaces an older result) and marks the file done.</summary>
    /// <summary>
    /// Stores the latest result of a file. <paramref name="vocabulary"/>: fingerprint of the vocabulary the pipeline used
    /// (<see cref="VocabularyChanges.Fingerprint"/>); a pending re-analysis of the file is done with this.
    /// </summary>
    public void SaveAnalysis(long file, AnalysisResult result, string pipeline, DateTimeOffset at, long durationMs, long size, long mtimeMs,
        string? vocabulary = null)
    {
        var ts = at.ToUnixTimeMilliseconds();
        using var tx = _db.BeginTransaction();
        // a new tag analysis is also a new chance for the sentence
        using (var del = Cmd("""
            DELETE FROM candidates WHERE file = $f; DELETE FROM reanalyse WHERE file = $f; DELETE FROM description_failures WHERE file = $f
            """, tx, "$f"))
        {
            Run(del, file);
        }
        using (var a = Cmd("""
            INSERT INTO analyses(file, pipeline, analyzed_at, image_type, image_type_p, frames, duration_ms, text, vocab)
            VALUES ($f, $p, $t, $it, $ip, $fr, $d, $tx, $v)
            ON CONFLICT(file) DO UPDATE SET pipeline = $p, analyzed_at = $t, image_type = $it, image_type_p = $ip, frames = $fr,
                duration_ms = $d, text = $tx, vocab = $v
            """, tx, "$f", "$p", "$t", "$it", "$ip", "$fr", "$d", "$tx", "$v"))
        {
            Run(a, file, pipeline, ts, (object?)result.ImageType ?? DBNull.Value, (object?)result.ImageTypeP ?? DBNull.Value, result.Frames, durationMs,
                (object?)result.Text ?? DBNull.Value, (object?)vocabulary ?? DBNull.Value);
        }
        using (var c = Cmd("""
            INSERT INTO candidates(file, ord, tag, kind, p_verify, p_cross, accepted, reason) VALUES ($f, $o, $tag, $k, $pv, $pc, $a, $r)
            ON CONFLICT(file, tag) DO NOTHING
            """, tx, "$f", "$o", "$tag", "$k", "$pv", "$pc", "$a", "$r"))
        {
            var ord = 0;
            foreach (var cand in result.Candidates)
            {
                Run(c, file, ord++, cand.Tag, KindName(cand.Kind), (object?)cand.PVerify ?? DBNull.Value, (object?)cand.PCross ?? DBNull.Value,
                    cand.Accepted ? 1 : 0, (object?)cand.Reason ?? DBNull.Value);
            }
        }
        using (var u = Cmd("INSERT INTO unknown_names(name, kind, file, seen_at) VALUES ($n, $k, $f, $t) ON CONFLICT DO NOTHING", tx, "$n", "$k", "$f", "$t"))
        {
            foreach (var n in result.UnknownNames)
            {
                Run(u, n.Name, KindName(n.Kind), file, ts);
            }
        }
        using (var s = Cmd("""
            UPDATE files SET status = 'done', status_detail = NULL, analyzed_at = $t, analyzed_size = $s, analyzed_mtime_ms = $m, attempts = 0
            WHERE id = $f
            """, tx, "$t", "$s", "$m", "$f"))
        {
            Run(s, ts, size, mtimeMs, file);
        }
        tx.Commit();
    }

    // ---- descriptions (one sentence per file, DescriptionStep) ---------------------------------------------------

    /// <summary>
    /// Stores the sentence of a file ('' = none) made with <paramref name="version"/> for the image type
    /// <paramref name="imageType"/> of its tag analysis, from the file as it was (<paramref name="size"/>,
    /// <paramref name="mtimeMs"/>). Replaces an older one; never touches the tags. <paramref name="durationMs"/>: how long
    /// the model took (null: not asked, e.g. no sentence for an own video).
    /// </summary>
    public void SaveDescription(long file, string text, DescriptionVariant variant, string? imageType, string version, DateTimeOffset at,
        long size, long mtimeMs, long? durationMs = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrEmpty(version);
        using var c = Cmd("""
            INSERT INTO descriptions(file, text, variant, image_type, version, described_at, size, mtime_ms, duration_ms)
            VALUES ($f, $t, $va, $it, $v, $at, $s, $m, $d)
            ON CONFLICT(file) DO UPDATE SET text = $t, variant = $va, image_type = $it, version = $v, described_at = $at, size = $s,
                mtime_ms = $m, duration_ms = $d
            """, null, "$f", "$t", "$va", "$it", "$v", "$at", "$s", "$m", "$d");
        Run(c, file, text, VariantName(variant), (object?)imageType ?? DBNull.Value, version, at.ToUnixTimeMilliseconds(), size, mtimeMs,
            (object?)durationMs ?? DBNull.Value);
        using var clear = Cmd("DELETE FROM description_failures WHERE file = $f", null, "$f");
        Run(clear, file);
    }

    /// <summary>
    /// The sentence of a file failed with <paramref name="version"/>: one more attempt for the file as it is
    /// (<paramref name="size"/>, <paramref name="mtimeMs"/>); another version or a changed file starts counting at 1.
    /// Returns the attempts so far; at <see cref="MaxAttempts"/> the file is left out (<see cref="NeedingDescription"/>).
    /// </summary>
    public int MarkDescriptionFailed(long file, string version, long size, long mtimeMs)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        using var c = Cmd("""
            INSERT INTO description_failures(file, version, attempts, size, mtime_ms) VALUES ($f, $v, 1, $s, $m)
            ON CONFLICT(file) DO UPDATE SET
                attempts = CASE WHEN version = $v AND size = $s AND mtime_ms = $m THEN attempts + 1 ELSE 1 END,
                version = $v, size = $s, mtime_ms = $m
            RETURNING attempts
            """, null, "$f", "$v", "$s", "$m");
        c.Parameters["$f"].Value = file;
        c.Parameters["$v"].Value = version;
        c.Parameters["$s"].Value = size;
        c.Parameters["$m"].Value = mtimeMs;
        return Convert.ToInt32(c.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The stored sentences that say something and are not marked to be made again: (file, sentence).</summary>
    public IReadOnlyList<(long File, string Text)> SentencesToCheck()
    {
        var result = new List<(long, string)>();
        using var q = Cmd("SELECT file, text FROM descriptions WHERE text <> '' AND version <> ''", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            result.Add((r.GetInt64(0), r.GetString(1)));
        }
        return result;
    }

    /// <summary>
    /// Marks the sentences of <paramref name="files"/> to be made again by the next run (no version is current); until
    /// then nothing replaces the sentence on the server. The user's judgement of such a sentence is dropped: it judged a
    /// sentence that goes away.
    /// </summary>
    public void DescribeAgain(IReadOnlyCollection<long> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        using var tx = _db.BeginTransaction();
        using var mark = Cmd("UPDATE descriptions SET version = '' WHERE file = $f", tx, "$f");
        using var judged = Cmd("DELETE FROM review_descriptions WHERE file = $f", tx, "$f");
        foreach (var f in files)
        {
            Run(mark, f);
            Run(judged, f);
        }
        tx.Commit();
    }

    /// <summary>Measured time per sentence (ms) and how many sentences it is based on - for estimates (null: none measured).</summary>
    public (int Files, double? AverageMs) DescriptionTime()
    {
        using var q = Cmd("SELECT COUNT(duration_ms), AVG(duration_ms) FROM descriptions WHERE duration_ms IS NOT NULL", null);
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetInt32(0), r.IsDBNull(1) ? null : r.GetDouble(1)) : (0, null);
    }

    /// <summary>The stored sentences of these files (also outdated ones): file → (text, variant, version).</summary>
    public IReadOnlyDictionary<long, (string Text, DescriptionVariant Variant, string Version)> Descriptions(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, (string, DescriptionVariant, string)>();
        using var q = Cmd("SELECT file, text, variant, version FROM descriptions", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                result[r.GetInt64(0)] = (r.GetString(1), ParseVariant(r.GetString(2)), r.GetString(3));
            }
        }
        return result;
    }

    /// <summary>
    /// Those of <paramref name="files"/> whose tags are analysed (the file as it is now) but whose sentence is missing or
    /// was made with another <paramref name="version"/>, of another state of the file, or for another image type than
    /// the tag analysis found. Order kept; missing files never; a file with the user's own sentence only in a sample
    /// (<see cref="SetOwnDescription"/>).
    /// </summary>
    public IReadOnlyList<CatalogFile> NeedingDescription(IEnumerable<CatalogFile> files, SentenceVersion version)
    {
        var open = new HashSet<long>();
        using (var q = Cmd($"""
            SELECT f.id FROM files f JOIN analyses a ON a.file = f.id LEFT JOIN descriptions d ON d.file = f.id
            WHERE {CurrentAnalysis} AND ({OutdatedDescription}) AND NOT {DescriptionGivenUp} AND NOT {OwnSentence}
            """, null, "$v", "$vm"))
        {
            Bind(q, version);
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                open.Add(r.GetInt64(0));
            }
        }
        return [.. files.Where(f => f.Status != FileStatus.Missing && open.Contains(f.Id))];
    }

    /// <summary>
    /// Whether this file, with its tags analysed as it is now, still needs a sentence of <paramref name="version"/> (see
    /// <see cref="NeedingDescription"/>); false if its tags are not analysed.
    /// </summary>
    public bool NeedsDescription(long file, SentenceVersion version)
    {
        using var q = Cmd($"""
            SELECT COUNT(*) FROM files f JOIN analyses a ON a.file = f.id LEFT JOIN descriptions d ON d.file = f.id
            WHERE f.id = $f AND {CurrentAnalysis} AND ({OutdatedDescription}) AND NOT {DescriptionGivenUp} AND NOT {OwnSentence}
            """, null, "$f", "$v", "$vm");
        q.Parameters["$f"].Value = file;
        Bind(q, version);
        return Convert.ToInt64(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// The sentences of these files that are current: made with <paramref name="version"/> of the file as it is now, for
    /// the image type of its current tag analysis (the opposite of <see cref="NeedingDescription"/>). '' = no sentence
    /// for this file (e.g. an own video). File → sentence.
    /// </summary>
    public IReadOnlyDictionary<long, string> CurrentDescriptions(IEnumerable<long> files, SentenceVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrEmpty(version.Base);
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, string>();
        using var q = Cmd($"""
            SELECT f.id, d.text FROM files f JOIN analyses a ON a.file = f.id JOIN descriptions d ON d.file = f.id
            WHERE {CurrentAnalysis} AND NOT ({OutdatedDescription})
            """, null, "$v", "$vm");
        Bind(q, version);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                result[r.GetInt64(0)] = r.GetString(1);
            }
        }
        return result;
    }

    /// <summary>The image type the tag analysis of this file found (null: unknown or not analysed).</summary>
    public string? ImageTypeOf(long file)
    {
        using var q = Cmd("SELECT image_type FROM analyses WHERE file = $f", null, "$f");
        q.Parameters["$f"].Value = file;
        return q.ExecuteScalar() is string type ? type : null;
    }

    /// <summary>
    /// The user's own sentence for a file (<see cref="OwnDescription.Clean"/>ed, not empty): replaces an earlier one. It
    /// goes to the server as the user's own and no sentence of the models replaces it.
    /// </summary>
    public void SetOwnDescription(long file, string text, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var c = Cmd("""
            INSERT INTO own_descriptions(file, text, written_at) VALUES ($f, $t, $at)
            ON CONFLICT(file) DO UPDATE SET text = excluded.text, written_at = excluded.written_at
            """, null, "$f", "$t", "$at");
        Run(c, file, text, at.ToUnixTimeMilliseconds());
    }

    /// <summary>"Use the sentence of the models": the file's own sentence goes (false: there was none).</summary>
    public bool RemoveOwnDescription(long file)
    {
        using var c = Cmd("DELETE FROM own_descriptions WHERE file = $f", null, "$f");
        c.Parameters["$f"].Value = file;
        return c.ExecuteNonQuery() > 0;
    }

    /// <summary>The user's own sentences of these files: file → sentence.</summary>
    public IReadOnlyDictionary<long, string> OwnDescriptions(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, string>();
        using var q = Cmd("SELECT file, text FROM own_descriptions", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                result[r.GetInt64(0)] = r.GetString(1);
            }
        }
        return result;
    }

    /// <summary>
    /// Own sentences the server does not hold as such yet (no record, another text, or recorded as the models'): file and
    /// sentence. Files gone locally are left out.
    /// </summary>
    public IReadOnlyList<(long File, string Text)> PendingOwnDescriptions()
    {
        var list = new List<(long, string)>();
        using var q = Cmd("""
            SELECT o.file, o.text, u.hash, u.source FROM own_descriptions o JOIN files f ON f.id = o.file
            LEFT JOIN description_uploads u ON u.file = o.file
            WHERE f.status <> 'missing' ORDER BY o.file
            """, null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(2) || r.GetString(3) != "manual" || r.GetString(2) != ImageText.Hash(r.GetString(1)))
            {
                list.Add((r.GetInt64(0), r.GetString(1)));
            }
        }
        return list;
    }

    /// <summary>
    /// Own sentences on the server whose file has none any more ("use the sentence of the models"): file and server file.
    /// They come off the server; the sentence of the models follows with the next comparison. Files gone locally are left
    /// out.
    /// </summary>
    public IReadOnlyList<(long File, long FileId)> PendingOwnDescriptionRemovals()
    {
        var list = new List<(long, long)>();
        using var q = Cmd("""
            SELECT u.file, u.file_id FROM description_uploads u JOIN files f ON f.id = u.file
            WHERE u.source = 'manual' AND f.status <> 'missing' AND NOT EXISTS (SELECT 1 FROM own_descriptions o WHERE o.file = u.file)
            ORDER BY u.file
            """, null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetInt64(1)));
        }
        return list;
    }

    /// <summary>Own sentences and their removals still to go to the server (<see cref="PendingOwnDescriptions"/>, <see cref="PendingOwnDescriptionRemovals"/>).</summary>
    public int PendingOwnDescriptionCount() => PendingOwnDescriptions().Count + PendingOwnDescriptionRemovals().Count;

    private const string CurrentAnalysis = "f.status = 'done' AND f.analyzed_size = f.size AND f.analyzed_mtime_ms = f.mtime_ms";

    // the meme sentence carries the switched-off areas its question left out (SentenceVersion.MemeSuffix)
    private const string OutdatedDescription =
        "d.file IS NULL OR d.version <> (CASE d.variant WHEN 'meme' THEN $vm ELSE $v END) OR d.size <> f.size OR d.mtime_ms <> f.mtime_ms " +
        "OR d.image_type IS NOT a.image_type";

    // $v: the version of plain sentences and of the failures, $vm: that of meme sentences
    private static void Bind(SqliteCommand q, SentenceVersion version)
    {
        q.Parameters["$v"].Value = version.Base;
        q.Parameters["$vm"].Value = version.For(DescriptionVariant.Meme);
    }

    // the user's own sentence stands for the file - except in a sample, whose sentences of the models are measured
    private const string OwnSentence =
        "(EXISTS (SELECT 1 FROM own_descriptions o WHERE o.file = f.id) AND NOT EXISTS (SELECT 1 FROM trial t WHERE t.file = f.id))";

    private static readonly string DescriptionGivenUp = $"""
        EXISTS (SELECT 1 FROM description_failures x WHERE x.file = f.id AND x.version = $v AND x.attempts >= {MaxAttempts}
            AND x.size = f.size AND x.mtime_ms = f.mtime_ms)
        """;

    private static string VariantName(DescriptionVariant v) => v switch
    {
        DescriptionVariant.Plain => "plain",
        DescriptionVariant.Meme => "meme",
        _ => "none",
    };

    private static DescriptionVariant ParseVariant(string s) => s switch
    {
        "plain" => DescriptionVariant.Plain,
        "meme" => DescriptionVariant.Meme,
        _ => DescriptionVariant.None,
    };

    /// <summary>Error or skipped, with a short reason (shown in the window and the log).</summary>
    public void MarkFile(long file, FileStatus status, string? detail)
    {
        using var c = Cmd("UPDATE files SET status = $st, status_detail = $d WHERE id = $f", null, "$st", "$d", "$f");
        Run(c, StatusName(status), (object?)detail ?? DBNull.Value, file);
    }

    /// <summary>
    /// The analysis of a file failed: status error with the reason, one more attempt with <paramref name="pipeline"/>
    /// (a different pipeline than that of the earlier attempts starts counting at 1).
    /// </summary>
    public void MarkFailed(long file, string detail, string pipeline)
    {
        using var c = Cmd("""
            UPDATE files SET status = 'error', status_detail = $d,
                attempts = CASE WHEN attempts_pipeline = $p THEN attempts + 1 ELSE 1 END, attempts_pipeline = $p
            WHERE id = $f
            """, null, "$d", "$p", "$f");
        Run(c, detail, pipeline, file);
    }

    /// <summary>Files that failed <see cref="MaxAttempts"/> times with <paramref name="pipeline"/> and are left out of runs.</summary>
    public int GivenUpCount(string pipeline)
    {
        using var q = Cmd("SELECT COUNT(*) FROM files WHERE status = 'error' AND attempts >= $max AND attempts_pipeline = $p", null, "$max", "$p");
        q.Parameters["$max"].Value = MaxAttempts;
        q.Parameters["$p"].Value = pipeline;
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Files whose sentence failed <see cref="MaxAttempts"/> times with <paramref name="version"/> of the step and is left
    /// out of runs (until the file changes, its tags are analysed again or the user asks to try again).
    /// </summary>
    public int DescriptionsGivenUp(string version)
    {
        using var q = Cmd($"SELECT COUNT(*) FROM files f WHERE f.status <> 'missing' AND {DescriptionGivenUp}", null, "$v");
        q.Parameters["$v"].Value = version;
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Files whose latest analysis is at <paramref name="since"/> or later (the yearly request for support).</summary>
    public int AnalysedSince(DateTimeOffset since)
    {
        using var q = Cmd("SELECT COUNT(*) FROM analyses WHERE analyzed_at >= $t", null, "$t");
        q.Parameters["$t"].Value = since.ToUnixTimeMilliseconds();
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The analysed files, newest analysis first, at most <paramref name="count"/> (the page "Start" shows the
    /// tagged ones of the selection among them).</summary>
    public IReadOnlyList<long> AnalysedLast(int count)
    {
        using var q = Cmd("""
            SELECT a.file FROM analyses a JOIN files f ON f.id = a.file
            WHERE f.status = 'done' ORDER BY a.analyzed_at DESC, a.file DESC LIMIT $n
            """, null, "$n");
        q.Parameters["$n"].Value = count;
        using var r = q.ExecuteReader();
        var ids = new List<long>();
        while (r.Read())
        {
            ids.Add(r.GetInt64(0));
        }
        return ids;
    }

    /// <summary>"Try failed files again": every failed file gets new attempts, also for its sentence; returns how many.</summary>
    public int ResetFailedAttempts()
    {
        using var tx = _db.BeginTransaction();
        using var count = Cmd("""
            SELECT COUNT(*) FROM (SELECT id FROM files WHERE status = 'error' AND attempts > 0 UNION SELECT file FROM description_failures)
            """, tx);
        var n = Convert.ToInt32(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        using var c = Cmd("UPDATE files SET attempts = 0 WHERE status = 'error' AND attempts > 0", tx);
        c.ExecuteNonQuery();
        using var d = Cmd("DELETE FROM description_failures", tx);
        d.ExecuteNonQuery();
        tx.Commit();
        return n;
    }

    /// <summary>
    /// Which of these files still need an analysis with <paramref name="pipeline"/> (none yet, older pipeline, or changed
    /// since). Files that failed <see cref="MaxAttempts"/> times with this pipeline are left out.
    /// </summary>
    public IReadOnlyList<CatalogFile> NeedingAnalysis(IEnumerable<CatalogFile> files, string pipeline)
    {
        var done = new HashSet<long>();
        using (var q = Cmd("SELECT id FROM files WHERE status = 'error' AND attempts >= $max AND attempts_pipeline = $p", null, "$max", "$p"))
        {
            q.Parameters["$max"].Value = MaxAttempts;
            q.Parameters["$p"].Value = pipeline;
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                done.Add(r.GetInt64(0)); // given up: not "done", but not to be tried again either
            }
        }
        using (var q = Cmd("""
            SELECT a.file FROM analyses a JOIN files f ON f.id = a.file
            WHERE a.pipeline = $p AND f.status = 'done' AND f.analyzed_size = f.size AND f.analyzed_mtime_ms = f.mtime_ms
              AND a.file NOT IN (SELECT file FROM reanalyse)
            """, null, "$p"))
        {
            q.Parameters["$p"].Value = pipeline;
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                done.Add(r.GetInt64(0));
            }
        }
        return [.. files.Where(f => f.Status != FileStatus.Missing && !done.Contains(f.Id))];
    }

    public IReadOnlyList<Candidate> CandidatesOf(long file)
    {
        using var q = Cmd("SELECT tag, kind, p_verify, p_cross, accepted, reason FROM candidates WHERE file = $f ORDER BY ord", null, "$f");
        q.Parameters["$f"].Value = file;
        var list = new List<Candidate>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Candidate(r.GetString(0), Enum.Parse<CandidateKind>(r.GetString(1), true), r.IsDBNull(2) ? null : r.GetDouble(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.GetInt64(4) == 1, r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    /// <summary>
    /// The rejected content terms and meme topics of these files' current analyses, in proposal order (the source of
    /// <see cref="TagSuggestions"/>); one query for every file.
    /// </summary>
    public IReadOnlyDictionary<long, IReadOnlyList<Candidate>> RejectedCandidates(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, List<Candidate>>();
        using var q = Cmd("SELECT file, tag, kind, p_verify, p_cross, reason FROM candidates WHERE accepted = 0 AND kind IN ('content','topic') ORDER BY file, ord", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            var f = r.GetInt64(0);
            if (wanted.Contains(f))
            {
                if (!result.TryGetValue(f, out var list))
                {
                    result[f] = list = [];
                }
                list.Add(new Candidate(r.GetString(1), Enum.Parse<CandidateKind>(r.GetString(2), true), r.IsDBNull(3) ? null : r.GetDouble(3),
                    r.IsDBNull(4) ? null : r.GetDouble(4), false, r.IsDBNull(5) ? null : r.GetString(5)));
            }
        }
        return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Candidate>)kv.Value);
    }

    /// <summary>Latest result per file: image type, accepted tags (in proposal order), text read from the images.</summary>
    public IReadOnlyDictionary<long, FileResult> Results(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, FileResult>();
        using (var q = Cmd("SELECT file, image_type, duration_ms, text FROM analyses", null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                if (wanted.Contains(r.GetInt64(0)))
                {
                    result[r.GetInt64(0)] = new FileResult(r.IsDBNull(1) ? null : r.GetString(1), new List<string>(), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3));
                }
            }
        }
        using (var q = Cmd("SELECT file, tag FROM candidates WHERE accepted = 1 ORDER BY file, ord", null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                if (result.TryGetValue(r.GetInt64(0), out var row))
                {
                    ((List<string>)row.Tags).Add(r.GetString(1));
                }
            }
        }
        return result;
    }

    /// <summary>Collected unknown names (for the approval list), most frequent first.</summary>
    public IReadOnlyList<(string Name, CandidateKind Kind, int Count)> UnknownNames()
    {
        using var q = Cmd("SELECT name, kind, COUNT(*) FROM unknown_names GROUP BY name, kind ORDER BY COUNT(*) DESC, name", null);
        var list = new List<(string, CandidateKind, int)>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetString(0), Enum.Parse<CandidateKind>(r.GetString(1), true), r.GetInt32(2)));
        }
        return list;
    }

    // ---- trial sample --------------------------------------------------------------------------------------

    /// <summary>
    /// The fixed trial sample. Drawn once (seeded, reproducible) from the catalog and stored, so repeated trial runs
    /// after tuning stay comparable. Memes: any media in the meme folder; photos: images in the photo folders (not the
    /// meme folder); videos: videos in the photo folders. Only files <paramref name="usable"/> allows (format switched on,
    /// within its size limit, RAW only after its own review - <see cref="FileFilter"/>). Returns the latest round, which
    /// may be a RAW round (<see cref="DrawRawRound"/>).
    /// </summary>
    public IReadOnlyList<CatalogFile> TrialSample(TrialSettings settings, Func<CatalogFile, bool> usable, DateTimeOffset now, int seed = 20261109)
    {
        if (!HasTrial())
        {
            DrawRound(1, settings, usable, now, seed);
        }
        return TrialFiles();
    }

    /// <summary>
    /// Draws a fresh trial round: same groups and sizes, but only files that were in no earlier round. The earlier rounds
    /// and their review marks stay stored. Returns the new round's files (empty if no unsampled file is left; then no
    /// round is added).
    /// </summary>
    public IReadOnlyList<CatalogFile> DrawNewTrial(TrialSettings settings, Func<CatalogFile, bool> usable, DateTimeOffset now, int seed = 20261109)
    {
        var round = TrialRound() + 1;
        DrawRound(round, settings, usable, now, seed + round - 1); // round 1 keeps the original seed
        return TrialRound() == round ? TrialFiles() : [];
    }

    /// <summary>Trial group of the files of a RAW review round.</summary>
    public const string RawGroup = "raw";

    /// <summary>
    /// Draws a RAW review round (a newly switched-on format is reviewed before the full run takes its
    /// files): up to <paramref name="count"/> files of <paramref name="rawFiles"/> that were in no earlier round, all in
    /// group <see cref="RawGroup"/>. It decides only about RAW (<see cref="RawReleaseState"/>); the main release keeps
    /// looking at the latest other round. Returns the new round's files (empty, and no round added, if none is left).
    /// Only after the main release (<paramref name="mainLimit"/>): the review view and
    /// the trial run show the latest round - a RAW round drawn earlier hid the unreviewed or failed main sample, and with
    /// it the main release and the solution assistant. Empty, and no round added, before that.
    /// </summary>
    public IReadOnlyList<CatalogFile> DrawRawRound(IEnumerable<CatalogFile> rawFiles, int count, ErrorLimit mainLimit, DateTimeOffset now, int seed = 20261115)
    {
        if (!ReleaseState.Of(this, mainLimit).Released)
        {
            return [];
        }
        var sampled = TrialIds(null);
        var round = TrialRound() + 1;
        var rnd = new Random(seed + round);
        var picks = rawFiles.Where(f => f.Status != FileStatus.Missing && !sampled.Contains(f.Id) && MediaFormats.Of(f.RemotePath)?.Group == FormatGroup.Raw)
            .DistinctBy(f => f.Id).OrderBy(f => f.RemotePath, StringComparer.Ordinal).ToList()
            .OrderBy(_ => rnd.Next()).Take(count).ToList();
        if (picks.Count == 0)
        {
            return [];
        }
        using (var tx = _db.BeginTransaction())
        {
            using var ins = Cmd("INSERT INTO trial(file, grp, added_at, round) VALUES ($f, $g, $t, $r)", tx, "$f", "$g", "$t", "$r");
            foreach (var f in picks)
            {
                Run(ins, f.Id, RawGroup, now.ToUnixTimeMilliseconds(), round);
            }
            tx.Commit();
        }
        return TrialFiles();
    }

    /// <summary>The latest round that is no RAW round (0 = none): the main release judges it.</summary>
    public int MainTrialRound() => Convert.ToInt32(ScalarCmd($"SELECT COALESCE(MAX(round), 0) FROM trial WHERE grp <> '{RawGroup}'"), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The latest RAW review round (0 = none): it decides whether RAW files join the full run.</summary>
    public int RawTrialRound() => Convert.ToInt32(ScalarCmd($"SELECT COALESCE(MAX(round), 0) FROM trial WHERE grp = '{RawGroup}'"), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The files of one trial round.</summary>
    public IReadOnlyList<CatalogFile> TrialFiles(int round) => FilesById(TrialIds(round));

    private void DrawRound(int round, TrialSettings settings, Func<CatalogFile, bool> usable, DateTimeOffset now, int seed)
    {
        var sampled = TrialIds(null);
        var all = Files().Where(f => f.Status != FileStatus.Missing && !sampled.Contains(f.Id) && !InScope(f.RemotePath, settings.Excluded) && usable(f)).ToList();
        var rnd = new Random(seed);
        var memeScope = settings.MemeFolder is null ? [] : new List<string> { settings.MemeFolder };
        var photoScope = settings.PhotoFolders.ToList();
        bool Meme(CatalogFile f) => InScope(f.RemotePath, memeScope);
        var picks = new List<(CatalogFile File, string Group)>();
        void Pick(IEnumerable<CatalogFile> pool, int n, string grp) =>
            picks.AddRange(pool.Where(f => !picks.Any(p => p.File.Id == f.Id)).OrderBy(f => f.RemotePath, StringComparer.Ordinal).ToList()
                .OrderBy(_ => rnd.Next()).Take(n).Select(f => (f, grp)));
        var images = all.Where(f => !Meme(f) && InScope(f.RemotePath, photoScope) && f.Kind != MediaKind.Video).ToList();
        Pick(all.Where(Meme), settings.Memes, "meme");
        Pick(images, settings.Photos, "photo");
        Pick(all.Where(f => !Meme(f) && InScope(f.RemotePath, photoScope) && f.Kind == MediaKind.Video), settings.Videos, "video");
        if (settings.FillWithImages)
        {
            Pick(images, settings.Memes + settings.Photos + settings.Videos - picks.Count, "photo"); // too few videos: more images
        }

        using var tx = _db.BeginTransaction();
        using var ins = Cmd("INSERT INTO trial(file, grp, added_at, round) VALUES ($f, $g, $t, $r)", tx, "$f", "$g", "$t", "$r");
        foreach (var (f, g) in picks)
        {
            Run(ins, f.Id, g, now.ToUnixTimeMilliseconds(), round);
        }
        tx.Commit();
    }

    public bool HasTrial() => Convert.ToInt64(ScalarCmd("SELECT COUNT(*) FROM trial"), System.Globalization.CultureInfo.InvariantCulture) > 0;

    /// <summary>Number of the latest trial round (0 = none drawn yet).</summary>
    public int TrialRound() => Convert.ToInt32(ScalarCmd("SELECT COALESCE(MAX(round), 0) FROM trial"), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The latest trial round without drawing one (empty if none was drawn yet). Review and gate use this.</summary>
    public IReadOnlyList<CatalogFile> TrialFiles() => FilesById(TrialIds(TrialRound()));

    /// <summary>
    /// The files whose review marks a measured error rate counts: those of the latest main round (<see cref="MainTrialRound"/>,
    /// the release judges it) and of the latest RAW round (<see cref="RawTrialRound"/>). Marks are one set per file, so a
    /// mark set in the review view's option "all analysed files" counts there too.
    /// </summary>
    public IReadOnlySet<long> MeasuredTrialIds()
    {
        var ids = new HashSet<long>();
        foreach (var round in new[] { MainTrialRound(), RawTrialRound() }.Where(r => r > 0))
        {
            ids.UnionWith(TrialIds(round));
        }
        return ids;
    }

    /// <summary>Every trial file of every round (all the user's reviews, e.g. for experiments).</summary>
    public IReadOnlyList<CatalogFile> AllTrialFiles() => FilesById(TrialIds(null));

    /// <summary>Current state of these files (e.g. after an analysis changed their status).</summary>
    public IReadOnlyList<CatalogFile> FilesById(IEnumerable<long> ids)
    {
        var set = ids as HashSet<long> ?? [.. ids];
        return set.Count == 0 ? [] : [.. Files().Where(f => set.Contains(f.Id))];
    }

    private HashSet<long> TrialIds(int? round)
    {
        var ids = new HashSet<long>();
        using var q = round is null ? Cmd("SELECT file FROM trial", null) : Cmd("SELECT file FROM trial WHERE round = $r", null, "$r");
        if (round is { } n)
        {
            q.Parameters[0].Value = n;
        }
        using var reader = q.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    /// <summary>Measured time per analysed file (ms) and how many files it is based on - for the remaining-time estimate.</summary>
    public (int Files, double? AverageMs) AnalysisTime()
    {
        using var q = Cmd("SELECT COUNT(*), AVG(duration_ms) FROM analyses", null);
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetInt32(0), r.IsDBNull(1) ? null : r.GetDouble(1)) : (0, null);
    }

    // ---- release despite the error rate ("Trotzdem starten") -----------------------------------------------

    /// <summary>Records that the user released <paramref name="round"/> despite <paramref name="stats"/> (fully reviewed only).</summary>
    public void SetGateOverride(int round, ReviewStats stats, DateTimeOffset at)
    {
        if (round < 1 || !stats.Complete || stats.ErrorRate is not { } rate)
        {
            throw new InvalidOperationException("Only a fully reviewed trial round can be released despite its error rate");
        }
        using var c = Cmd("""
            INSERT INTO gate_override(round, error_rate, tags, wrong, at) VALUES ($r, $e, $t, $w, $at)
            ON CONFLICT(round) DO UPDATE SET error_rate = excluded.error_rate, tags = excluded.tags, wrong = excluded.wrong, at = excluded.at
            """, null, "$r", "$e", "$t", "$w", "$at");
        Run(c, round, rate, stats.Tags, stats.Wrong, at.ToUnixTimeMilliseconds());
    }

    public GateOverride? GateOverrideOf(int round)
    {
        using var q = Cmd("SELECT error_rate, tags, wrong, at FROM gate_override WHERE round = $r", null, "$r");
        q.Parameters["$r"].Value = round;
        using var r = q.ExecuteReader();
        return r.Read() ? new GateOverride(round, r.GetDouble(0), r.GetInt32(1), r.GetInt32(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))) : null;
    }

    // ---- release a full run started with ----------------------------------------------------------------

    /// <summary>
    /// Records that a full run started with <paramref name="round"/> released under <paramref name="pipeline"/>.
    /// The first time per pipeline stays (every run start calls this); a new pipeline renews it - its analyses were
    /// reviewed again before the round passed. Callers check the release first (<see cref="TagUploader.ReleaseForRun"/>).
    /// </summary>
    public void RecordRelease(int round, string pipeline, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeline);
        using var c = Cmd("""
            INSERT INTO releases(round, pipeline, released_at) VALUES ($r, $p, $at)
            ON CONFLICT(round) DO UPDATE SET pipeline = excluded.pipeline, released_at = excluded.released_at
            WHERE releases.pipeline <> excluded.pipeline
            """, null, "$r", "$p", "$at");
        Run(c, round, pipeline, at.ToUnixTimeMilliseconds());
    }

    /// <summary>The recorded release of <paramref name="round"/>, or null.</summary>
    public (string Pipeline, DateTimeOffset At)? RecordedRelease(int round)
    {
        using var q = Cmd("SELECT pipeline, released_at FROM releases WHERE round = $r", null, "$r");
        q.Parameters["$r"].Value = round;
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1))) : null;
    }

    /// <summary>
    /// Files of trial round <paramref name="round"/> whose analysis was made with another pipeline than
    /// <paramref name="pipeline"/>: their review measured that other pipeline, never this one.
    /// Only files the measurement counts (status done, as in <see cref="ReviewItems"/>): a sample file that is missing or
    /// failed keeps its old analysis, but it is not part of the review stats - and a missing file is never analysed again,
    /// so counting it would lock the release for good.
    /// </summary>
    public int TrialAnalysesOfOtherPipeline(int round, string pipeline)
    {
        using var q = Cmd("""
            SELECT COUNT(*) FROM trial t JOIN analyses a ON a.file = t.file JOIN files f ON f.id = t.file
            WHERE t.round = $r AND a.pipeline <> $p AND f.status = 'done'
            """, null, "$r", "$p");
        q.Parameters["$r"].Value = round;
        q.Parameters["$p"].Value = pipeline;
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Analysed files (status done) whose analysis was made with another pipeline than <paramref name="pipeline"/>: settings
    /// that give that pipeline analyse these again, the others keep their analysis (back to earlier settings).
    /// </summary>
    public int AnalysedWithOtherPipeline(string pipeline)
    {
        using var q = Cmd("SELECT COUNT(*) FROM analyses a JOIN files f ON f.id = a.file WHERE a.pipeline <> $p AND f.status = 'done'", null, "$p");
        q.Parameters["$p"].Value = pipeline;
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Files of trial round <paramref name="round"/> the user first reviewed with other models than
    /// <paramref name="models"/> (the models' part of a pipeline, <see cref="ModelIdentity.PartOf"/>). Such a round never
    /// releases these models (only a fresh sample does), not even after the trial run analysed
    /// it again - the judgements were made on the old models' tags. Only files the measurement counts (status done).
    /// </summary>
    public int TrialReviewsOfOtherModels(int round, string models)
    {
        using var q = Cmd("""
            SELECT COUNT(*) FROM trial t JOIN review_files r ON r.file = t.file JOIN files f ON f.id = t.file
            WHERE t.round = $r AND f.status = 'done' AND r.first_models <> $m
            """, null, "$r", "$m");
        q.Parameters["$r"].Value = round;
        q.Parameters["$m"].Value = models;
        return Convert.ToInt32(q.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---- uploads (tags this program put on the server) ------------------------------------------------------

    /// <summary>Upload records of these files (including tags the user deleted on the server: <c>Gone</c>).</summary>
    public IReadOnlyList<UploadRecord> Uploads(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var list = new List<UploadRecord>();
        using var q = Cmd("SELECT file, tag, source, file_id, gone_at IS NOT NULL FROM uploads ORDER BY file, tag", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                list.Add(new UploadRecord(r.GetInt64(0), r.GetString(1), r.GetString(2) == "manual" ? TagSource.Manual : TagSource.Ai, r.GetInt64(3), r.GetBoolean(4)));
            }
        }
        return list;
    }

    /// <summary>All AI tags this program put on the server and still counts as there (not deleted by the user as far as known).</summary>
    public IReadOnlyList<UploadRecord> AiUploads()
    {
        var list = new List<UploadRecord>();
        using var q = Cmd("SELECT file, tag, file_id FROM uploads WHERE source = 'ai' AND gone_at IS NULL ORDER BY file_id, file, tag", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add(new UploadRecord(r.GetInt64(0), r.GetString(1), TagSource.Ai, r.GetInt64(2), false));
        }
        return list;
    }

    /// <summary>
    /// The tags on the most files among those this program uploaded (AI and manual, not deleted by the user as far as
    /// known), most files first - examples for the search help on the overview.
    /// </summary>
    public IReadOnlyList<(string Tag, int Files)> TopUploadedTags(int max)
    {
        var list = new List<(string, int)>();
        using var q = Cmd("""
            SELECT tag, COUNT(DISTINCT file) AS n FROM uploads WHERE gone_at IS NULL GROUP BY tag ORDER BY n DESC, tag LIMIT $max
            """, null, "$max");
        q.Parameters["$max"].Value = max;
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetString(0), r.GetInt32(1)));
        }
        return list;
    }

    /// <summary>
    /// Per term (term list page): the files whose current analysis gives it as an AI tag (not marked wrong in the review),
    /// and the server files this program uploaded it to as an AI tag (not deleted by the user as far as known).
    /// </summary>
    public IReadOnlyDictionary<string, (int Files, int OnServer)> TermUse()
    {
        var use = new Dictionary<string, (int Files, int OnServer)>(StringComparer.Ordinal);
        using (var q = Cmd("""
            SELECT c.tag, COUNT(*) FROM candidates c
            WHERE c.accepted = 1 AND NOT EXISTS (SELECT 1 FROM review_marks m WHERE m.file = c.file AND m.tag = c.tag)
            GROUP BY c.tag
            """, null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                use[r.GetString(0)] = (r.GetInt32(1), 0);
            }
        }
        using (var q = Cmd("SELECT tag, COUNT(DISTINCT file_id) FROM uploads WHERE source = 'ai' AND gone_at IS NULL GROUP BY tag", null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                use[r.GetString(0)] = (use.GetValueOrDefault(r.GetString(0)).Files, r.GetInt32(1));
            }
        }
        return use;
    }

    /// <summary>
    /// The files something of this program is on the server for: a tag (not deleted by the user as far as known), an
    /// image text or a description - what the Nextcloud search can find already (the overview).
    /// </summary>
    public IReadOnlySet<long> FilesOnServer()
    {
        var set = new HashSet<long>();
        using var q = Cmd($"SELECT file FROM uploads WHERE gone_at IS NULL UNION SELECT file FROM {TextUploadsTable} UNION SELECT file FROM {DescriptionUploadsTable}", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetInt64(0));
        }
        return set;
    }

    /// <summary>The server confirmed it added this tag for us (a later manual upload of the same tag upgrades the record).</summary>
    public void RecordUpload(long file, string tag, TagSource source, long fileId, DateTimeOffset at)
    {
        using var c = Cmd("""
            INSERT INTO uploads(file, tag, source, file_id, uploaded_at, gone_at) VALUES ($f, $t, $s, $id, $at, NULL)
            ON CONFLICT(file, tag) DO UPDATE SET source = excluded.source, file_id = excluded.file_id, uploaded_at = excluded.uploaded_at, gone_at = NULL
            """, null, "$f", "$t", "$s", "$id", "$at");
        Run(c, file, tag, source == TagSource.Manual ? "manual" : "ai", fileId, at.ToUnixTimeMilliseconds());
    }

    /// <summary>We removed this tag from the server ourselves.</summary>
    public void ForgetUpload(long file, string tag)
    {
        using var c = Cmd("DELETE FROM uploads WHERE file = $f AND tag = $t", null, "$f", "$t");
        Run(c, file, tag);
    }

    /// <summary>The tag vanished from the server without us removing it: the user deleted it, never upload it again.</summary>
    public void MarkUploadGone(long file, string tag, DateTimeOffset at)
    {
        using var c = Cmd("UPDATE uploads SET gone_at = $at WHERE file = $f AND tag = $t AND gone_at IS NULL", null, "$at", "$f", "$t");
        Run(c, at.ToUnixTimeMilliseconds(), file, tag);
    }

    // ---- image texts on the server (server app 0.4.0+) -------------------------------------------------------

    /// <summary>
    /// Server file and hash of the image text this program last put on the server, per file (only files that have one
    /// there). A different server file than the current one means: not on the current one.
    /// </summary>
    public IReadOnlyDictionary<long, (long FileId, string Hash)> TextUploads(IEnumerable<long> files) => UploadsIn(TextUploadsTable, files);

    /// <summary>The same as <see cref="TextUploads"/> for the descriptions.</summary>
    public IReadOnlyDictionary<long, (long FileId, string Hash)> DescriptionUploads(IEnumerable<long> files) =>
        UploadsIn(DescriptionUploadsTable, files);

    private const string TextUploadsTable = "text_uploads";
    private const string DescriptionUploadsTable = "description_uploads";

    /// <param name="table">One of the two constants above (never input).</param>
    private Dictionary<long, (long FileId, string Hash)> UploadsIn(string table, IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var map = new Dictionary<long, (long FileId, string Hash)>();
        using var q = Cmd($"SELECT file, file_id, hash FROM {table}", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                map[r.GetInt64(0)] = (r.GetInt64(1), r.GetString(2));
            }
        }
        return map;
    }

    /// <summary>All image texts this program put on the server: local file and server file id.</summary>
    public IReadOnlyList<(long File, long FileId)> AllTextUploads() => AllUploadsIn(TextUploadsTable);

    /// <summary>
    /// All sentences of the models this program put on the server: local file and server file id. The user's own ones are
    /// not among them - "remove all AI tags" and the switch "remove" leave them.
    /// </summary>
    public IReadOnlyList<(long File, long FileId)> AllDescriptionUploads() => AllUploadsIn(DescriptionUploadsTable, "WHERE source = 'ai'");

    /// <summary>Those of these files whose sentence on the server is the user's own (recorded with source "manual").</summary>
    public IReadOnlySet<long> OwnDescriptionUploads(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var set = new HashSet<long>();
        using var q = Cmd("SELECT file FROM description_uploads WHERE source = 'manual'", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                set.Add(r.GetInt64(0));
            }
        }
        return set;
    }

    /// <param name="where">A fixed condition of the callers above (never input).</param>
    private List<(long File, long FileId)> AllUploadsIn(string table, string where = "")
    {
        var list = new List<(long, long)>();
        using var q = Cmd($"SELECT file, file_id FROM {table} {where} ORDER BY file_id, file", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetInt64(1)));
        }
        return list;
    }

    /// <summary>The server holds this text (hash) for the file now.</summary>
    public void RecordTextUpload(long file, long fileId, string hash, DateTimeOffset at) => RecordUploadIn(TextUploadsTable, file, fileId, hash, at);

    /// <summary>The server holds this description (hash) for the file now; <paramref name="own"/>: the user's own sentence.</summary>
    public void RecordDescriptionUpload(long file, long fileId, string hash, DateTimeOffset at, bool own = false)
    {
        using var c = Cmd("""
            INSERT INTO description_uploads(file, file_id, hash, uploaded_at, source) VALUES ($f, $id, $h, $at, $s)
            ON CONFLICT(file) DO UPDATE SET file_id = excluded.file_id, hash = excluded.hash, uploaded_at = excluded.uploaded_at,
                source = excluded.source
            """, null, "$f", "$id", "$h", "$at", "$s");
        Run(c, file, fileId, hash, at.ToUnixTimeMilliseconds(), own ? "manual" : "ai");
    }

    private void RecordUploadIn(string table, long file, long fileId, string hash, DateTimeOffset at)
    {
        using var c = Cmd($"""
            INSERT INTO {table}(file, file_id, hash, uploaded_at) VALUES ($f, $id, $h, $at)
            ON CONFLICT(file) DO UPDATE SET file_id = excluded.file_id, hash = excluded.hash, uploaded_at = excluded.uploaded_at
            """, null, "$f", "$id", "$h", "$at");
        Run(c, file, fileId, hash, at.ToUnixTimeMilliseconds());
    }

    /// <summary>The server holds no text of ours for the file (any more).</summary>
    public void ForgetTextUpload(long file) => ForgetUploadIn(TextUploadsTable, file);

    /// <summary>The server holds no description of ours for the file (any more).</summary>
    public void ForgetDescriptionUpload(long file) => ForgetUploadIn(DescriptionUploadsTable, file);

    private void ForgetUploadIn(string table, long file)
    {
        using var c = Cmd($"DELETE FROM {table} WHERE file = $f", null, "$f");
        Run(c, file);
    }

    // ---- review of the descriptions -------------------------------------------------------------------------

    /// <summary>
    /// The user saw sentence <paramref name="text"/> of the file in the review and judged it (<paramref name="wrong"/>).
    /// Counts only while the file's sentence is still this text.
    /// </summary>
    public void SetDescriptionReview(long file, string text, bool wrong, DateTimeOffset at)
    {
        using var c = Cmd("""
            INSERT INTO review_descriptions(file, text, wrong, reviewed_at) VALUES ($f, $t, $w, $at)
            ON CONFLICT(file) DO UPDATE SET text = excluded.text, wrong = excluded.wrong, reviewed_at = excluded.reviewed_at
            """, null, "$f", "$t", "$w", "$at");
        Run(c, file, text, wrong ? 1 : 0, at.ToUnixTimeMilliseconds());
    }

    /// <summary>The judged sentences of these files: file → (sentence the user saw, wrong).</summary>
    public IReadOnlyDictionary<long, (string Text, bool Wrong)> DescriptionReviews(IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var map = new Dictionary<long, (string, bool)>();
        using var q = Cmd("SELECT file, text, wrong FROM review_descriptions", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                map[r.GetInt64(0)] = (r.GetString(1), r.GetInt64(2) == 1);
            }
        }
        return map;
    }

    /// <summary>The sentences of trial round <paramref name="round"/> were released under <paramref name="version"/> (first time kept).</summary>
    public void RecordDescriptionRelease(int round, string version, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        using var c = Cmd("""
            INSERT INTO description_releases(round, version, released_at) VALUES ($r, $v, $at)
            ON CONFLICT(round) DO UPDATE SET version = excluded.version, released_at = excluded.released_at
            WHERE description_releases.version <> excluded.version
            """, null, "$r", "$v", "$at");
        Run(c, round, version, at.ToUnixTimeMilliseconds());
    }

    /// <summary>The recorded release of the sentences of <paramref name="round"/>, or null.</summary>
    public (string Version, DateTimeOffset At)? RecordedDescriptionRelease(int round)
    {
        using var q = Cmd("SELECT version, released_at FROM description_releases WHERE round = $r", null, "$r");
        q.Parameters["$r"].Value = round;
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1))) : null;
    }

    /// <summary>
    /// Those of <paramref name="files"/> whose sentence was made after the recorded release of trial round
    /// <paramref name="round"/> with the version of that release (none without a recorded release).
    /// </summary>
    public IReadOnlySet<long> DescribedAfterRelease(int round, IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new HashSet<long>();
        using var q = Cmd("""
            SELECT d.file FROM descriptions d JOIN description_releases rel ON rel.round = $r
            WHERE d.version = rel.version AND d.described_at > rel.released_at
            """, null, "$r");
        q.Parameters["$r"].Value = round;
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (wanted.Contains(r.GetInt64(0)))
            {
                result.Add(r.GetInt64(0));
            }
        }
        return result;
    }

    // ---- review (user marks wrong tags) ----------------------------------------------------------------------

    /// <summary>Marks (or unmarks) one tag of a file as wrong.</summary>
    public void SetWrong(long file, string tag, bool wrong, DateTimeOffset at)
    {
        using var c = wrong
            ? Cmd("INSERT INTO review_marks(file, tag, marked_at) VALUES ($f, $t, $at) ON CONFLICT DO NOTHING", null, "$f", "$t", "$at")
            : Cmd("DELETE FROM review_marks WHERE file = $f AND tag = $t", null, "$f", "$t");
        if (wrong)
        {
            Run(c, file, tag, at.ToUnixTimeMilliseconds());
        }
        else
        {
            Run(c, file, tag);
        }
    }

    /// <summary>
    /// "The user has looked at this file": valid for the current analysis only (a later analysis needs a new look). The
    /// models of the FIRST look stay: a file once reviewed is no fresh sample for other models.
    /// </summary>
    public void MarkReviewed(long file, DateTimeOffset at)
    {
        using var c = Cmd($"""
            INSERT INTO review_files(file, pipeline, reviewed_at, seen_tags, first_models)
            SELECT a.file, a.pipeline, $at, (SELECT group_concat(c.tag, char(10)) FROM candidates c WHERE c.file = a.file AND c.accepted = 1),
                {ModelIdentity.SqlPartOf("a.pipeline")}
            FROM analyses a WHERE a.file = $f
            ON CONFLICT(file) DO UPDATE SET pipeline = excluded.pipeline, reviewed_at = excluded.reviewed_at, seen_tags = excluded.seen_tags
            """, null, "$at", "$f");
        Run(c, at.ToUnixTimeMilliseconds(), file);
    }

    /// <summary>
    /// "Checked" in the review view's option "all analysed files": the user looked at this file and
    /// its marks are meant (table <c>checked_files</c>). No review of a trial round - see the migration to v17.
    /// </summary>
    public void MarkChecked(long file, DateTimeOffset at)
    {
        using var c = Cmd("""
            INSERT INTO checked_files(file, checked_at) VALUES ($f, $at)
            ON CONFLICT(file) DO UPDATE SET checked_at = excluded.checked_at
            """, null, "$f", "$at");
        Run(c, file, at.ToUnixTimeMilliseconds());
    }

    /// <summary>Files checked (<see cref="MarkChecked"/>) after their current analysis - a new analysis needs a new look.</summary>
    public IReadOnlySet<long> CheckedFiles()
    {
        var set = new HashSet<long>();
        using var q = Cmd("SELECT k.file FROM checked_files k JOIN analyses a ON a.file = k.file WHERE k.checked_at >= a.analyzed_at", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetInt64(0));
        }
        return set;
    }

    /// <summary>
    /// AI tags this program put on the server that the user marked wrong and then checked the file with "Geprüft, weiter"
    /// in the option "all analysed files": they come off the server (<see cref="ManualTags.SyncPendingAsync"/>).
    /// Only own AI tags still counted as on the server; a mark set after the last check waits for the next one (the user
    /// may still change it while looking). Files gone locally are left out. The sample's own upload is unchanged.
    /// </summary>
    public IReadOnlyList<UploadRecord> PendingWrongUploads()
    {
        var list = new List<UploadRecord>();
        using var q = Cmd(PendingWrongSql("u.file, u.tag, u.file_id"), null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add(new UploadRecord(r.GetInt64(0), r.GetString(1), TagSource.Ai, r.GetInt64(2), false));
        }
        return list;
    }

    /// <summary>How many records <see cref="PendingWrongUploads"/> would return (cheap, for the background check).</summary>
    public int PendingWrongCount() => Convert.ToInt32(ScalarCmd(PendingWrongSql("COUNT(*)")), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Sentences this program put on the server that the user marked wrong and then checked the file with "Geprüft, weiter"
    /// in the option "all analysed files": they come off the server like AI tags (<see cref="PendingWrongUploads"/>,
    /// <see cref="ManualTags.SyncPendingAsync"/>). Only where the server holds the very sentence marked wrong (hash of the
    /// upload record); a mark set after the last check waits for the next one. Files gone locally are left out.
    /// </summary>
    public IReadOnlyList<(long File, long FileId)> PendingWrongDescriptions()
    {
        var list = new List<(long, long)>();
        using var q = Cmd("""
            SELECT u.file, u.file_id, u.hash, r.text FROM description_uploads u
            JOIN review_descriptions r ON r.file = u.file AND r.wrong = 1
            JOIN checked_files k ON k.file = u.file AND k.checked_at >= r.reviewed_at
            JOIN files f ON f.id = u.file
            WHERE u.source = 'ai' AND f.status <> 'missing' ORDER BY u.file
            """, null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            if (r.GetString(2) == ImageText.Hash(r.GetString(3)))
            {
                list.Add((r.GetInt64(0), r.GetInt64(1)));
            }
        }
        return list;
    }

    /// <summary>How many sentences <see cref="PendingWrongDescriptions"/> would return.</summary>
    public int PendingWrongDescriptionCount() => PendingWrongDescriptions().Count;

    private static string PendingWrongSql(string columns) => $"""
        SELECT {columns} FROM uploads u
        JOIN review_marks m ON m.file = u.file AND m.tag = u.tag
        JOIN checked_files k ON k.file = u.file AND k.checked_at >= m.marked_at
        JOIN files f ON f.id = u.file
        WHERE u.source = 'ai' AND u.gone_at IS NULL AND f.status <> 'missing'
        """;

    /// <summary>Adds (or removes) a tag the user says is missing for a file. The caller validates the tag.</summary>
    public void SetMissing(long file, string tag, bool missing, DateTimeOffset at)
    {
        if (missing && !Vocabulary.IsValidTag(tag))
        {
            throw new ArgumentException("not a valid tag", nameof(tag));
        }
        using var c = missing
            ? Cmd("INSERT INTO review_missing(file, tag, added_at) VALUES ($f, $t, $at) ON CONFLICT DO NOTHING", null, "$f", "$t", "$at")
            : Cmd("DELETE FROM review_missing WHERE file = $f AND tag = $t", null, "$f", "$t");
        if (missing)
        {
            Run(c, file, tag, at.ToUnixTimeMilliseconds());
        }
        else
        {
            Run(c, file, tag);
        }
    }

    /// <summary>
    /// The user's tags (table <c>review_missing</c>: manual tags) that this program has not put on the server yet, of
    /// files that are still there. A tag with an upload record - also one the user deleted in Nextcloud - is not pending.
    /// </summary>
    public IReadOnlyList<(CatalogFile File, string Tag)> PendingManualTags()
    {
        var rows = new List<(long File, string Tag)>();
        using (var q = Cmd("""
            SELECT m.file, m.tag FROM review_missing m JOIN files f ON f.id = m.file
            WHERE f.status <> 'missing' AND NOT EXISTS (SELECT 1 FROM uploads u WHERE u.file = m.file AND u.tag = m.tag)
            ORDER BY m.file, m.added_at
            """, null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                rows.Add((r.GetInt64(0), r.GetString(1)));
            }
        }
        var files = FilesById(rows.Select(x => x.File).Distinct()).ToDictionary(f => f.Id);
        return [.. rows.Where(x => files.ContainsKey(x.File)).Select(x => (files[x.File], x.Tag))];
    }

    /// <summary>
    /// Files of the selection that need an extension of Windows to be read: HEIC/HEIF and WebP images by their
    /// file name (whatever their state), and videos that were skipped for want of a decoder. Missing files do not count.
    /// </summary>
    public CodecFiles CountCodecFiles(FileSettings? files = null)
    {
        var on = files ?? FileSettings.Default;
        var counts = CountCodecFilesOfAnyFormat();
        bool AnyOn(params string[] keys) => keys.Any(k => on.IsOn(MediaFormats.ByName(k)!));
        // RAW: only formats switched on; DNG reads Windows without the extension
        var raw = on.IsOn(FormatGroup.Raw)
            ? Files().Count(f => f.Status != FileStatus.Missing && MediaFormats.Of(f.RemotePath) is { Group: FormatGroup.Raw } fmt && fmt.Key != "dng" && on.IsOn(fmt))
            : 0;
        return new CodecFiles(AnyOn("heic", "heif") ? counts.Heic : 0, AnyOn("webp") ? counts.Webp : 0, counts.VideosWithoutDecoder, raw);
    }

    private CodecFiles CountCodecFilesOfAnyFormat()
    {
        // the skip reason the analysis writes (English, ImageException), up to its first placeholder - not a copy of its
        // wording that would silently count nothing after a text change
        var noDecoder = L10n.InEnglish(nameof(Strings.Video_NoDecoder));
        noDecoder = noDecoder[..(noDecoder.IndexOf('{', StringComparison.Ordinal) is var i and >= 0 ? i : noDecoder.Length)];
        using var q = Cmd("""
            SELECT
              COALESCE(SUM(lower(remote_path) LIKE '%.heic' OR lower(remote_path) LIKE '%.heif'), 0),
              COALESCE(SUM(lower(remote_path) LIKE '%.webp'), 0),
              COALESCE(SUM(status = 'skipped' AND kind = 'video' AND substr(status_detail, 1, length($nd)) = $nd), 0)
            FROM files WHERE status <> 'missing'
            """, null, "$nd");
        q.Parameters["$nd"].Value = noDecoder;
        using var r = q.ExecuteReader();
        r.Read();
        return new CodecFiles(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
    }

    /// <summary>How many tags <see cref="PendingManualTags"/> would return (cheap, for the background check).</summary>
    public int PendingManualCount() => Convert.ToInt32(ScalarCmd("""
        SELECT COUNT(*) FROM review_missing m JOIN files f ON f.id = m.file
        WHERE f.status <> 'missing' AND NOT EXISTS (SELECT 1 FROM uploads u WHERE u.file = m.file AND u.tag = m.tag)
        """), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Tags the user says are missing, per file.</summary>
    public IReadOnlyDictionary<long, IReadOnlySet<string>> MissingTags(IEnumerable<long> files) => TagsPerFile("SELECT file, tag FROM review_missing ORDER BY added_at", files);

    /// <summary>Tags the user rejected per file (also those no longer proposed).</summary>
    public IReadOnlyDictionary<long, IReadOnlySet<string>> WrongTags(IEnumerable<long> files) => TagsPerFile("SELECT file, tag FROM review_marks", files);

    private Dictionary<long, IReadOnlySet<string>> TagsPerFile(string sql, IEnumerable<long> files)
    {
        var wanted = files.ToHashSet();
        var result = new Dictionary<long, IReadOnlySet<string>>();
        using var q = Cmd(sql, null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            var f = r.GetInt64(0);
            if (wanted.Contains(f))
            {
                if (!result.TryGetValue(f, out var set))
                {
                    result[f] = set = new HashSet<string>(StringComparer.Ordinal);
                }
                ((HashSet<string>)set).Add(r.GetString(1));
            }
        }
        return result;
    }

    /// <summary>Everything the review view needs for these files: result, wrong marks, reviewed flag (only analysed files).</summary>
    public IReadOnlyList<ReviewItem> ReviewItems(IReadOnlyList<CatalogFile> files)
    {
        var results = Results(files.Select(f => f.Id));
        var wrong = WrongTags(files.Select(f => f.Id));
        var missing = MissingTags(files.Select(f => f.Id));
        var current = new HashSet<long>();
        var seen = new Dictionary<long, IReadOnlySet<string>>();
        // Analysed after the recorded release of their round, with the pipeline of that release
        var afterRelease = new HashSet<long>();
        using (var q = Cmd("""
            SELECT a.file FROM analyses a JOIN trial t ON t.file = a.file JOIN releases rel ON rel.round = t.round
            WHERE a.pipeline = rel.pipeline AND a.analyzed_at > rel.released_at
            """, null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                afterRelease.Add(r.GetInt64(0));
            }
        }
        using (var q = Cmd("SELECT r.file, r.reviewed_at >= a.analyzed_at, r.seen_tags FROM review_files r JOIN analyses a ON a.file = r.file", null))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.GetBoolean(1))
                {
                    current.Add(r.GetInt64(0));
                }
                if (!r.IsDBNull(2))
                {
                    seen[r.GetInt64(0)] = r.GetString(2).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                }
            }
        }
        return [.. files
            .Where(f => f.Status == FileStatus.Done && results.ContainsKey(f.Id))
            .OrderBy(f => f.RemotePath, StringComparer.Ordinal)
            .Select(f =>
            {
                var res = results[f.Id];
                var seenTags = seen.TryGetValue(f.Id, out var s) ? s : null;
                // reviewed: looked at after this analysis, or every tag of this analysis was already seen before
                var reviewed = current.Contains(f.Id) || (seenTags is not null && res.Tags.All(seenTags.Contains));
                return new ReviewItem(f, res, wrong.TryGetValue(f.Id, out var w) ? w : new HashSet<string>(), reviewed)
                {
                    Missing = missing.TryGetValue(f.Id, out var m) ? m : new HashSet<string>(),
                    Seen = seenTags ?? new HashSet<string>(),
                    Held = !reviewed && res.Tags.Count > 0 && afterRelease.Contains(f.Id),
                };
            })];
    }

    // ---- vocabulary changes (targeted re-analysis, see VocabularyChanges) ---------------------------------------

    /// <summary>Ids of the files queued for a new analysis because of a vocabulary change.</summary>
    public IReadOnlySet<long> QueuedForReanalysis()
    {
        var set = new HashSet<long>();
        using var q = Cmd("SELECT file FROM reanalyse", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            set.Add(r.GetInt64(0));
        }
        return set;
    }

    /// <summary>Files queued for a new analysis because of a vocabulary change.</summary>
    public int PendingReanalysis() => Convert.ToInt32(ScalarCmd("SELECT COUNT(*) FROM reanalyse r JOIN files f ON f.id = r.file WHERE f.status = 'done'"), System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Analysis facts per file of the given pipeline, grouped by the vocabulary fingerprint the analysis used.</summary>
    internal Dictionary<string, List<(long File, string? ImageType, string? Text)>> AnalysesByVocabulary(string pipeline)
    {
        var result = new Dictionary<string, List<(long, string?, string?)>>(StringComparer.Ordinal);
        using var q = Cmd("SELECT file, COALESCE(vocab, ''), image_type, text FROM analyses WHERE pipeline = $p", null, "$p");
        q.Parameters["$p"].Value = pipeline;
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            var key = r.GetString(1);
            if (!result.TryGetValue(key, out var list))
            {
                result[key] = list = [];
            }
            list.Add((r.GetInt64(0), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        }
        return result;
    }

    internal string? VocabularySnapshot(string fingerprint)
    {
        using var q = Cmd("SELECT terms FROM vocab_snapshots WHERE hash = $h", null, "$h");
        q.Parameters["$h"].Value = fingerprint;
        return q.ExecuteScalar() as string;
    }

    /// <summary>The fingerprint of the vocabulary last applied for this tag language, or null before the first.</summary>
    internal string? AppliedVocabulary(string language)
    {
        using var q = Cmd("SELECT hash FROM vocab_applied WHERE language = $l", null, "$l");
        q.Parameters["$l"].Value = language;
        return q.ExecuteScalar() as string;
    }

    /// <summary>Every candidate (accepted or not) as (file, tag, kind).</summary>
    internal List<(long File, string Tag, string Kind)> AllCandidates()
    {
        var list = new List<(long, string, string)>();
        using var q = Cmd("SELECT file, tag, kind FROM candidates", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        }
        return list;
    }

    internal List<(long File, string Name, CandidateKind Kind)> AllUnknownNames()
    {
        var list = new List<(long, string, CandidateKind)>();
        using var q = Cmd("SELECT file, name, kind FROM unknown_names", null);
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetString(1), Enum.Parse<CandidateKind>(r.GetString(2), true)));
        }
        return list;
    }

    /// <summary>
    /// One transaction: stores the snapshot of the current vocabulary and records it as applied for its tag language,
    /// drops accepted tags that are no longer in it (they are then removed from the server by the next upload - own AI
    /// tags only), queues the given files and moves all other analyses of <paramref name="oldFingerprints"/> to the
    /// current fingerprint (nothing changes for them).
    /// </summary>
    internal void ApplyVocabularyChange(string fingerprint, string snapshot, string language, IReadOnlyCollection<string> allTerms, string pipeline,
        IReadOnlyCollection<string> oldFingerprints, IReadOnlyDictionary<long, string> queue, DateTimeOffset at)
    {
        var ts = at.ToUnixTimeMilliseconds();
        using var tx = _db.BeginTransaction();
        // one fingerprint can stand for several groupings of the same terms: the latest is kept (for "Add back")
        using (var s = Cmd("INSERT INTO vocab_snapshots(hash, terms, first_seen) VALUES ($h, $t, $at) ON CONFLICT(hash) DO UPDATE SET terms = excluded.terms",
                   tx, "$h", "$t", "$at"))
        {
            Run(s, fingerprint, snapshot, ts);
        }
        using (var a = Cmd("""
            INSERT INTO vocab_applied(language, hash, at) VALUES ($l, $h, $at)
            ON CONFLICT(language) DO UPDATE SET hash = excluded.hash, at = excluded.at
            """, tx, "$l", "$h", "$at"))
        {
            Run(a, language, fingerprint, ts);
        }
        using (var d = Cmd("""
            UPDATE candidates SET accepted = 0, reason = 'no longer in the vocabulary'
            WHERE accepted = 1 AND tag NOT IN (SELECT value FROM json_each($terms))
            """, tx, "$terms"))
        {
            Run(d, System.Text.Json.JsonSerializer.Serialize(allTerms));
        }
        using (var q = Cmd("INSERT INTO reanalyse(file, reason, added_at) VALUES ($f, $r, $at) ON CONFLICT DO NOTHING", tx, "$f", "$r", "$at"))
        {
            foreach (var (file, reason) in queue)
            {
                Run(q, file, reason, ts);
            }
        }
        using (var u = Cmd("""
            UPDATE analyses SET vocab = $new
            WHERE pipeline = $p AND COALESCE(vocab, '') = $old AND file NOT IN (SELECT file FROM reanalyse)
            """, tx, "$new", "$p", "$old"))
        {
            foreach (var old in oldFingerprints)
            {
                Run(u, fingerprint, pipeline, old);
            }
        }
        tx.Commit();
    }

    private object? ScalarCmd(string sql)
    {
        using var c = Cmd(sql, null);
        return c.ExecuteScalar();
    }

    public static bool InScope(string remotePath, IReadOnlyList<string> scopes) =>
        scopes.Any(s => s == "/" || remotePath.StartsWith(s + "/", StringComparison.Ordinal));

    public static string StatusName(FileStatus s) => s.ToString().ToLowerInvariant();

    public static FileStatus ParseStatus(string s) => Enum.Parse<FileStatus>(s, ignoreCase: true);

    private static string KindName(MediaKind k) => k.ToString().ToLowerInvariant();

    private static string KindName(CandidateKind k) => k.ToString().ToLowerInvariant();

    private static MediaKind ParseKind(string s) => Enum.Parse<MediaKind>(s, ignoreCase: true);

    private SqliteCommand Cmd(string sql, SqliteTransaction? tx, params string[] parameters)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        c.Transaction = tx;
        foreach (var p in parameters)
        {
            c.Parameters.Add(new SqliteParameter { ParameterName = p });
        }
        return c;
    }

    private static void Run(SqliteCommand c, params object[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            c.Parameters[i].Value = values[i];
        }
        c.ExecuteNonQuery();
    }

    private static void Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var c = db.CreateCommand();
        c.CommandText = sql;
        c.Transaction = tx;
        c.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var c = db.CreateCommand();
        c.CommandText = sql;
        return c.ExecuteScalar();
    }
}

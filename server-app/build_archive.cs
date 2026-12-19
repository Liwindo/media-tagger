// Builds the deployable Nextcloud app archive: safe, anonymous and reproducible.
//
// - Only the app folder 'medientagger/' is packed (no tests, vendor or dev tooling).
// - Unix permissions are fixed: directories 0755, files 0644 (never world-writable).
// - Owner/group are 0/0 with empty names; no machine user names end up in the archive.
// - Entries are sorted and timestamps fixed (git commit time of the app folder, or SOURCE_DATE_EPOCH),
//   line endings normalised to LF, gzip header without name/time, so the same source yields the same SHA-256.
// - The build FAILS if the app code contains absolute local paths, secrets/tokens, private keys, e-mail
//   addresses, or the current machine's user/computer name or git identity (discovered at runtime).
//
// - The build FAILS if the app folder differs from the last commit (changed, new or ignored files): the archive carries
//   the time of that commit and must contain exactly it. "--allow-uncommitted" for a development build.
// - Only text files (php, js, css, json, svg, xml, md, ...) get LF; any other file is packed byte for byte.
// - The content list (SHA-256 and path of every packed file, sorted) does not depend on the commit time: a build of the
//   same app files elsewhere has the same list. "--write-content <file>" writes it, "--expect-content <file>" stops
//   (and deletes the archive) unless the archive has exactly that content.
//
// Usage (from server-app/):  dotnet run build_archive.cs              -> builds build/medientagger-<version>.tar.gz
//                            dotnet run build_archive.cs -- --self-test   -> negative controls + reproducibility
//                            dotnet run build_archive.cs -- --allow-uncommitted   -> development build of the working tree
//                            dotnet run build_archive.cs -- --write-content <file> | --expect-content <file>
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property TreatWarningsAsErrors=true
#:property InvariantGlobalization=true
#:property PublishAot=false

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var here = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? Directory.GetCurrentDirectory();
if (args.Contains("--self-test"))
{
    return SelfTest.Run(here);
}
string? FileArgument(string name)
{
    var i = Array.IndexOf(args, name);
    return i < 0 ? null : i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? Path.GetFullPath(args[i + 1]) : "";
}
var (writeContent, expectContent) = (FileArgument("--write-content"), FileArgument("--expect-content"));
if (writeContent == "" || expectContent == "")
{
    Console.Error.WriteLine("BUILD FAILED - --write-content and --expect-content need a file");
    return 1;
}
return Builder.Run(here, allowUncommitted: args.Contains("--allow-uncommitted"), writeContent: writeContent, expectContent: expectContent);

static class Builder
{
    public const string AppName = "medientagger";

    static readonly (string Pattern, string What)[] StaticForbidden =
    [
        (@"(?<![A-Za-z])[A-Za-z]:[\\/]", "absolute Windows path"),  // single drive letter, not 'http:/'
        (@"(?<![\w.])/(home|Users|root|var/www|srv)/", "absolute Unix home/web path"),
        (@"medientagger_[A-Za-z0-9_-]{20,}", "API token"),
        (@"-----BEGIN [A-Z ]*PRIVATE KEY-----", "private key"),
        (@"\b[A-Za-z0-9]{5}-[A-Za-z0-9]{5}-[A-Za-z0-9]{5}-[A-Za-z0-9]{5}-[A-Za-z0-9]{5}\b", "Nextcloud app password"),
        (@"(password|passwd|secret)\s*[:=]\s*['""][^'""]+['""]", "hard-coded credential"),
        (@"[A-Za-z0-9._%+-]+@(?!example\.)[A-Za-z0-9.-]+\.[A-Za-z]{2,}", "e-mail address"),
    ];

    public static int Run(string serverAppDir, bool allowUncommitted = false, string? writeContent = null, string? expectContent = null)
    {
        var appDir = Path.Combine(serverAppDir, AppName);
        var outDir = Path.Combine(serverAppDir, "build");
        if (expectContent is not null && !File.Exists(expectContent))
        {
            Console.Error.WriteLine($"BUILD FAILED - no content list {expectContent}");
            return 1;
        }
        if (!allowUncommitted)
        {
            var changed = Uncommitted(serverAppDir);
            if (changed is null || changed.Count > 0)
            {
                Console.Error.WriteLine("BUILD FAILED - the app folder differs from the last commit (commit first;"
                                        + " development build: --allow-uncommitted):");
                (changed ?? ["git status not readable"]).ForEach(c => Console.Error.WriteLine("  " + c));
                return 1;
            }
        }
        var problems = Scan(serverAppDir, appDir, PersonalIdentifiers(serverAppDir));
        if (problems.Count > 0)
        {
            Console.Error.WriteLine("BUILD FAILED - content not allowed in the app code:");
            problems.ForEach(p => Console.Error.WriteLine("  " + p));
            return 1;
        }
        var (archive, digest, files, mtime, content) = Build(serverAppDir, appDir, outDir, BuildTime(serverAppDir));
        if (expectContent is not null)
        {
            var expected = File.ReadAllLines(expectContent).Where(l => l.Length > 0).ToList();
            if (!expected.SequenceEqual(content))
            {
                File.Delete(archive);
                File.Delete(archive + ".sha256");
                Console.Error.WriteLine($"BUILD FAILED - the archive differs from the content list {expectContent} (archive deleted):");
                expected.Except(content).ToList().ForEach(l => Console.Error.WriteLine("  expected: " + l));
                content.Except(expected).ToList().ForEach(l => Console.Error.WriteLine("  built:    " + l));
                return 1;
            }
            Console.WriteLine($"Content equals the content list: {content.Count} files");
        }
        if (writeContent is not null)
        {
            File.WriteAllText(writeContent, string.Join("\n", content) + "\n", Encoding.ASCII);
            Console.WriteLine($"Content list written: {writeContent}");
        }
        Console.WriteLine($"Archive: {archive}");
        Console.WriteLine($"SHA256:  {digest}");
        Console.WriteLine($"Files:   {files}, timestamp: {mtime}");
        return 0;
    }

    /// <summary>
    /// The project's public addresses (repository, project page, donation pages). They carry the public account name, which may equal
    /// a name of the build machine; only these addresses - alone or with a path below them - are exempt from the
    /// personal-identifier check, any other occurrence of the name still fails the build.
    /// </summary>
    public static readonly string[] PublicLinks =
    [
        "https://github.com/Liwindo/media-tagger",
        "https://raw.githubusercontent.com/Liwindo/media-tagger",
        "https://github.com/sponsors/Liwindo",
        "https://ko-fi.com/liwindo",
        "https://liwindo.github.io/media-tagger",
    ];

    /// <summary>Identifiers of whoever builds - discovered at runtime, never written down.</summary>
    public static List<string> PersonalIdentifiers(string gitDir)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Environment.UserName, Environment.MachineName, Environment.UserDomainName,
            Git(gitDir, "config", "user.name"), Git(gitDir, "config", "user.email"),
        };
        foreach (var v in new[] { "USERNAME", "USER", "USERDOMAIN", "COMPUTERNAME" })
        {
            ids.Add(Environment.GetEnvironmentVariable(v) ?? "");
        }
        return ids.Where(i => i.Length >= 3).Order(StringComparer.Ordinal).ToList();
    }

    public static List<string> Scan(string baseDir, string appDir, IEnumerable<string> personal)
    {
        var rules = StaticForbidden.Select(r => (r.Pattern, r.What, Personal: false))
            .Concat(personal.Select(p => (Pattern: Regex.Escape(p), What: "personal identifier of the build machine", Personal: true)))
            .Select(r => (Rx: new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)), r.What, r.Personal))
            .ToList();
        var problems = new List<string>();
        foreach (var f in Directory.EnumerateFiles(appDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            // App store rules: no repository or development leftovers in the archive
            var rel = Rel(appDir, f);
            if (rel.Split('/').Any(s => DevSegments.Contains(s)) || DevExtensions.Contains(Path.GetExtension(f)))
            {
                problems.Add($"{Rel(baseDir, f)}: development file");
            }
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(f));
            var masked = MaskPublicLinks(text);
            foreach (var (rx, what, isPersonal) in rules)
            {
                foreach (Match m in rx.Matches(isPersonal ? masked : text))
                {
                    var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                    problems.Add($"{Rel(baseDir, f)}:{line}: {what}");
                }
            }
        }
        return problems;
    }

    /// <summary>
    /// The text with each public link blanked out (same length, so line numbers stay): the link alone or followed by a
    /// path, query, quote, tag or white space - not a longer name such as another repository.
    /// </summary>
    static string MaskPublicLinks(string text)
    {
        foreach (var link in PublicLinks)
        {
            text = Regex.Replace(text, Regex.Escape(link) + @"(?=[/?#""'<>)\s]|$)", m => new string(' ', m.Length),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        }
        return text;
    }

    /// <summary>
    /// Files of the app folder that differ from the last commit - changed, new or ignored; null if git
    /// cannot tell (no repository, no git).
    /// </summary>
    public static List<string>? Uncommitted(string gitDir) =>
        TryGit(gitDir, "status", "--porcelain", "--ignored", "--untracked-files=all", "--", AppName) is { } status
            ? [.. status.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : null;

    public static long BuildTime(string gitDir)
    {
        var env = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH");
        if (!string.IsNullOrEmpty(env))
        {
            return long.Parse(env, System.Globalization.CultureInfo.InvariantCulture);
        }
        var t = Git(gitDir, "log", "-1", "--format=%ct", "--", AppName);
        return long.TryParse(t, out var v) ? v : 0;
    }

    /// <summary>The app store accepts archives up to 20 MB.</summary>
    public const long MaxArchiveBytes = 20L * 1024 * 1024;

    static readonly HashSet<string> DevSegments = new(StringComparer.OrdinalIgnoreCase) { ".git", ".github", "node_modules", "tests", "vendor", ".idea", ".vscode" };
    static readonly HashSet<string> DevExtensions = new(StringComparer.OrdinalIgnoreCase) { ".map", ".ts", ".orig", ".bak", ".rej", ".log", ".swp" };

    public static (string Archive, string Sha256, int Files, long Mtime, List<string> Content) Build(string baseDir, string appDir, string outDir, long mtime,
        long maxBytes = MaxArchiveBytes)
    {
        var content = new List<string>();
        var version = XDocument.Load(Path.Combine(appDir, "appinfo", "info.xml")).Root?.Element("version")?.Value
            ?? throw new InvalidOperationException("info.xml has no <version>");
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
        {
            throw new InvalidOperationException($"invalid version '{version}'");
        }
        Directory.CreateDirectory(outDir);
        var archive = Path.Combine(outDir, $"{AppName}-{version}.tar.gz");
        var when = DateTimeOffset.FromUnixTimeSeconds(mtime);

        var entries = Directory.EnumerateFileSystemEntries(appDir, "*", SearchOption.AllDirectories)
            .Append(appDir)
            .Select(p => (Path: p, Name: Rel(baseDir, p), IsDir: Directory.Exists(p)))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();

        using var raw = new MemoryStream();
        using (var tar = new TarWriter(raw, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var e in entries)
            {
                var entry = new UstarTarEntry(e.IsDir ? TarEntryType.Directory : TarEntryType.RegularFile, e.IsDir ? e.Name + "/" : e.Name)
                {
                    Uid = 0, Gid = 0, UserName = "", GroupName = "", ModificationTime = when,
                    Mode = e.IsDir
                        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                };
                if (!e.IsDir)
                {
                    var fileBytes = File.ReadAllBytes(e.Path);
                    var data = TextExtensions.Contains(Path.GetExtension(e.Path)) ? ToLf(fileBytes) : fileBytes;
                    content.Add($"{Convert.ToHexStringLower(SHA256.HashData(data))}  {e.Name}");
                    entry.DataStream = new MemoryStream(data);
                }
                tar.WriteEntry(entry);
            }
        }

        using (var fs = File.Create(archive))
        using (var gz = new GZipStream(fs, CompressionLevel.SmallestSize))
        {
            raw.Position = 0;
            raw.CopyTo(gz);
        }
        var size = new FileInfo(archive).Length;
        if (size > maxBytes)
        {
            File.Delete(archive);
            throw new InvalidOperationException($"archive too large: {size} bytes (app store limit {maxBytes})");
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive)));
        File.WriteAllText(archive + ".sha256", $"{digest}  {Path.GetFileName(archive)}", Encoding.ASCII);
        return (archive, digest, entries.Count(e => !e.IsDir), mtime, content);
    }

    /// <summary>Files that get LF line endings (any other file - an image, a font - is packed unchanged).</summary>
    static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".php", ".js", ".mjs", ".css", ".json", ".svg", ".xml", ".md", ".txt", ".html", ".htm", ".xsd" };

    static byte[] ToLf(byte[] data)
    {
        var o = new MemoryStream(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            if (!(data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n'))
            {
                o.WriteByte(data[i]);
            }
        }
        return o.ToArray();
    }

    static string Rel(string baseDir, string path) => Path.GetRelativePath(baseDir, path).Replace('\\', '/');

    static string Git(string dir, params string[] args) => TryGit(dir, args) ?? "";

    /// <summary>Git's output, or null if git is missing, fails or takes too long (callers that must tell "nothing" from
    /// "unknown" use this one).</summary>
    static string? TryGit(string dir, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(30_000))
            {
                p.Kill();
                return null;
            }
            return p.ExitCode == 0 ? stdout.Trim() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Negative controls: every planted leak must be caught; a clean app must build reproducibly with safe metadata.</summary>
static class SelfTest
{
    public static int Run(string serverAppDir)
    {
        var fail = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {what}");
            fail += ok ? 0 : 1;
        }

        var personal = Builder.PersonalIdentifiers(serverAppDir);
        Check(personal.Count > 0, $"personal identifiers discovered at runtime ({personal.Count})");

        // Leaks are assembled at runtime so this file itself never contains a matching literal.
        var drive = "C" + ":" + "\\";
        var leaks = new (string Content, string Expect)[]
        {
            ($"$p = '{drive}temp\\x';", "absolute Windows path"),
            ("$p = '/" + "home/someone/x';", "absolute Unix home/web path"),
            ("$t = '" + "medien" + "tagger_" + new string('B', 43) + "';", "API token"),
            ("-----BEGIN RSA PRIV" + "ATE KEY-----", "private key"),
            (string.Join("-", Enumerable.Repeat("Ab1cD", 5)), "Nextcloud app password"),
            ("$x = pass" + "word = 'hunter22';", "hard-coded credential"),
            ("// contact: someone" + "@" + "mail.test.org", "e-mail address"),
        }.ToList();
        foreach (var id in personal)
        {
            leaks.Add(($"// built by {id.ToUpperInvariant()}", "personal identifier of the build machine"));
        }

        var tmp = Directory.CreateTempSubdirectory("medientagger-selftest-");
        try
        {
            var app = Path.Combine(tmp.FullName, Builder.AppName);
            Directory.CreateDirectory(Path.Combine(app, "appinfo"));
            Directory.CreateDirectory(Path.Combine(app, "lib"));
            File.WriteAllText(Path.Combine(app, "appinfo", "info.xml"),
                "<?xml version=\"1.0\"?>\r\n<info><id>medientagger</id><version>9.8.7</version><author>Medientagger contributors</author></info>\r\n");
            File.WriteAllText(Path.Combine(app, "lib", "A.php"), "<?php\r\n// see https://example.org and http://localhost:8080/x\r\nreturn 1;\r\n");

            Check(Builder.Scan(tmp.FullName, app, personal).Count == 0, "clean app passes the scan (no false positives on URLs)");

            // The public account name as a name of the build machine: the project's links pass, the name anywhere else fails.
            var account = new Uri(Builder.PublicLinks[0]).Segments[1].TrimEnd('/');
            var links = Path.Combine(app, "lib", "Links.php");
            File.WriteAllText(links, "<?php\n// " + string.Join("\n// ", Builder.PublicLinks.Select(l => l + " " + l + "/issues")) + "\n");
            Check(Builder.Scan(tmp.FullName, app, [account]).Count == 0, "the project's public links pass the scan");
            foreach (var other in new[] { Builder.PublicLinks[0] + "-copy", $"https://github.com/{account}/other", $"https://raw.githubusercontent.com/{account}/other", $"https://{account}.github.io/other", $"{account}.github.io/media-tagger", $"// by {account}" })
            {
                File.WriteAllText(links, "<?php\n" + other + "\n");
                Check(Builder.Scan(tmp.FullName, app, [account]).Any(h => h.EndsWith(": personal identifier of the build machine", StringComparison.Ordinal)),
                    $"the account name outside the public links is detected ({other.Replace(account, "<account>", StringComparison.Ordinal)})");
            }
            File.Delete(links);

            foreach (var (content, expect) in leaks)
            {
                var f = Path.Combine(app, "lib", "Leak.php");
                File.WriteAllText(f, "<?php\n" + content + "\n");
                var hits = Builder.Scan(tmp.FullName, app, personal);
                Check(hits.Any(h => h.EndsWith(": " + expect, StringComparison.Ordinal) && h.Contains("lib/Leak.php:2:", StringComparison.Ordinal)),
                    $"detects {expect}");
                File.Delete(f);
            }

            // development leftovers (app store: no .git etc.)
            foreach (var dev in new[] { ".git/config", "node_modules/x/index.js", "tests/A.php", "js/app.js.map", "lib/A.php.orig" })
            {
                var f = Path.Combine(app, dev.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(f)!);
                File.WriteAllText(f, "x");
                Check(Builder.Scan(tmp.FullName, app, personal).Any(h => h.Contains(dev, StringComparison.Ordinal) && h.EndsWith(": development file", StringComparison.Ordinal)),
                    $"rejects development file {dev}");
                File.Delete(f);
                var top = Path.Combine(app, dev.Split('/')[0]);
                if (Directory.Exists(top) && dev.Split('/')[0] is not ("js" or "lib"))
                {
                    Directory.Delete(top, recursive: true);
                }
            }
            var jsDir = Path.Combine(app, "js");
            if (Directory.Exists(jsDir))
            {
                Directory.Delete(jsDir, recursive: true);
            }

            // app store size limit
            try
            {
                Builder.Build(tmp.FullName, app, Path.Combine(tmp.FullName, "out-small"), 1_700_000_000, maxBytes: 10);
                Check(false, "rejects an archive over the size limit");
            }
            catch (InvalidOperationException e) when (e.Message.StartsWith("archive too large", StringComparison.Ordinal))
            {
                Check(!File.Exists(Path.Combine(tmp.FullName, "out-small", "medientagger-9.8.7.tar.gz")), "rejects an archive over the size limit (and deletes it)");
            }

            var out1 = Path.Combine(tmp.FullName, "out1");
            var out2 = Path.Combine(tmp.FullName, "out2");
            var r1 = Builder.Build(tmp.FullName, app, out1, 1_700_000_000);
            var r2 = Builder.Build(tmp.FullName, app, out2, 1_700_000_000);
            Check(r1.Sha256 == r2.Sha256, "two builds are byte-identical (reproducible)");
            Check(File.ReadAllText(r1.Archive + ".sha256") == $"{r1.Sha256}  medientagger-9.8.7.tar.gz", "checksum file written");

            using var gz = new GZipStream(File.OpenRead(r1.Archive), CompressionMode.Decompress);
            using var reader = new TarReader(gz);
            var names = new List<string>();
            var metaOk = true;
            var lfOk = true;
            while (reader.GetNextEntry() is { } e)
            {
                names.Add(e.Name);
                var dir = e.EntryType == TarEntryType.Directory;
                metaOk &= e.Uid == 0 && e.Gid == 0 && e.ModificationTime.ToUnixTimeSeconds() == 1_700_000_000
                    && e is UstarTarEntry u && u.UserName == "" && u.GroupName == ""
                    && (int)e.Mode == (dir ? 0b111_101_101 : 0b110_100_100);
                if (!dir && e.DataStream is { } ds)
                {
                    using var ms = new MemoryStream();
                    ds.CopyTo(ms);
                    lfOk &= !ms.ToArray().Contains((byte)'\r');
                }
            }
            Check(names.SequenceEqual(["medientagger/", "medientagger/appinfo/", "medientagger/appinfo/info.xml", "medientagger/lib/", "medientagger/lib/A.php"]),
                "only the app folder, sorted, relative paths: " + string.Join(", ", names));
            Check(metaOk, "dirs 0755, files 0644, owner 0/0 without names, fixed mtime");
            Check(lfOk, "line endings converted to LF");

            var gzBytes = File.ReadAllBytes(r1.Archive);
            Check(gzBytes[3] == 0 && gzBytes[4] == 0 && gzBytes[5] == 0 && gzBytes[6] == 0 && gzBytes[7] == 0,
                "gzip header: no file name, no timestamp");

            // Only text files get LF - a binary file (a future PNG icon) is packed byte for byte
            byte[] binary = [0x89, (byte)'P', (byte)'N', (byte)'G', (byte)'\r', (byte)'\n', 0x1A, (byte)'\n', 0, (byte)'\r', (byte)'\n', 0xFF];
            var img = Path.Combine(app, "img");
            Directory.CreateDirectory(img);
            File.WriteAllBytes(Path.Combine(img, "app.png"), binary);
            var r3 = Builder.Build(tmp.FullName, app, Path.Combine(tmp.FullName, "out3"), 1_700_000_000);
            byte[]? packed = null;
            using (var gz3 = new GZipStream(File.OpenRead(r3.Archive), CompressionMode.Decompress))
            using (var reader3 = new TarReader(gz3))
            {
                while (reader3.GetNextEntry() is { } e3)
                {
                    if (e3.Name == "medientagger/img/app.png" && e3.DataStream is { } ds3)
                    {
                        using var ms3 = new MemoryStream();
                        ds3.CopyTo(ms3);
                        packed = ms3.ToArray();
                    }
                }
            }
            Check(packed is not null && packed.SequenceEqual(binary), "a binary file is packed unchanged (no LF conversion)");
            Directory.Delete(img, recursive: true);

            // A state that is not committed is not built - the archive would carry the time of the last
            // commit and look like it, but contain other files (a git repository of its own, so the project is untouched)
            var repo = Path.Combine(tmp.FullName, "repo");
            CopyDir(app, Path.Combine(repo, Builder.AppName));
            void Git(params string[] a)
            {
                var psi = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var x in a)
                {
                    psi.ArgumentList.Add(x);
                }
                using var p = Process.Start(psi)!;
                p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                p.WaitForExit();
            }
            Git("init", "-q");
            Git("add", "-A");
            Git("-c", "user.name=selftest", "-c", "user.email=selftest@example.org", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "state");
            Check(Quiet(() => Builder.Run(repo)) == 0, "a committed state builds");
            File.AppendAllText(Path.Combine(repo, Builder.AppName, "lib", "A.php"), "// changed after the commit\r\n");
            Check(Quiet(() => Builder.Run(repo)) != 0, "a state that is not committed is refused");
            Check(Quiet(() => Builder.Run(repo, allowUncommitted: true)) == 0, "a development build of the working tree with --allow-uncommitted");
            Git("-c", "user.name=selftest", "-c", "user.email=selftest@example.org", "-c", "commit.gpgsign=false", "commit", "-q", "-a", "-m", "change");
            File.WriteAllText(Path.Combine(repo, ".gitignore"), "*.cache\n");
            Git("add", ".gitignore");
            Git("-c", "user.name=selftest", "-c", "user.email=selftest@example.org", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "ignore");
            Check(Quiet(() => Builder.Run(repo)) == 0, "committed again: builds");
            File.WriteAllText(Path.Combine(repo, Builder.AppName, "lib", "left.cache"), "x");
            Check(Quiet(() => Builder.Run(repo)) != 0, "an ignored file in the app folder is refused too (it would be packed)");
            File.Delete(Path.Combine(repo, Builder.AppName, "lib", "left.cache"));

            // The content list: SHA-256 of every packed file as packed; another build checks against it
            var list = Path.Combine(tmp.FullName, "content.sha256");
            Check(Quiet(() => Builder.Run(repo, writeContent: list)) == 0 && File.Exists(list), "a build writes its content list");
            var listed = File.Exists(list) ? File.ReadAllLines(list).Where(l => l.Length > 0).ToList() : [];
            var archived = new List<string>();
            var built = Path.Combine(repo, "build", "medientagger-9.8.7.tar.gz");
            using (var gz4 = new GZipStream(File.OpenRead(built), CompressionMode.Decompress))
            using (var reader4 = new TarReader(gz4))
            {
                while (reader4.GetNextEntry() is { } e4)
                {
                    if (e4.EntryType != TarEntryType.Directory && e4.DataStream is { } ds4)
                    {
                        using var ms4 = new MemoryStream();
                        ds4.CopyTo(ms4);
                        archived.Add($"{Convert.ToHexStringLower(SHA256.HashData(ms4.ToArray()))}  {e4.Name}");
                    }
                }
            }
            Check(listed.Count > 0 && listed.SequenceEqual(archived), "the content list names every packed file with the SHA-256 of its packed bytes: " + string.Join(", ", listed.Select(l => l[66..])));
            Check(Quiet(() => Builder.Run(repo, expectContent: list)) == 0 && File.Exists(built), "the same content builds against its list");
            var firstDigest = File.ReadAllText(built + ".sha256");
            Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", "1600000000");
            try
            {
                Check(Quiet(() => Builder.Run(repo, expectContent: list)) == 0 && File.ReadAllText(built + ".sha256") != firstDigest,
                    "another commit time: another archive, the same content list");
            }
            finally
            {
                Environment.SetEnvironmentVariable("SOURCE_DATE_EPOCH", null);
            }
            var changedList = Path.Combine(tmp.FullName, "changed.sha256");
            var cases = new (string What, IEnumerable<string> Lines)[]
            {
                ("a changed file", listed.Select((l, i) => i == 0 ? (l[0] == '0' ? "1" : "0") + l[1..] : l)),
                ("a missing file", listed.Skip(1)),
                ("an additional file", listed.Append(new string('0', 64) + "  medientagger/lib/B.php")),
            };
            foreach (var (what, lines) in cases)
            {
                File.WriteAllText(changedList, string.Join("\n", lines) + "\n");
                Check(Quiet(() => Builder.Run(repo, expectContent: changedList)) != 0 && !File.Exists(built) && !File.Exists(built + ".sha256"),
                    $"an archive that differs from the content list is refused and deleted ({what})");
            }
            Check(Quiet(() => Builder.Run(repo, expectContent: Path.Combine(tmp.FullName, "missing.sha256"))) != 0, "a missing content list is refused");
        }
        finally
        {
            // git writes its objects read-only: clear that first, or the temporary folder could not be deleted
            foreach (var f in tmp.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                f.Attributes = FileAttributes.Normal;
            }
            tmp.Delete(recursive: true);
        }
        Console.WriteLine(fail == 0 ? "ALL PASSED" : $"{fail} FAILED");
        return fail == 0 ? 0 : 1;
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from))
        {
            File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
        }
        foreach (var d in Directory.EnumerateDirectories(from))
        {
            CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
        }
    }

    /// <summary>Runs a build of the self-test without its output: an expected refusal must not read like a failed build.</summary>
    static int Quiet(Func<int> build)
    {
        var (o, e) = (Console.Out, Console.Error);
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
        try
        {
            return build();
        }
        finally
        {
            Console.SetOut(o);
            Console.SetError(e);
        }
    }
}

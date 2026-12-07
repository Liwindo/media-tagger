using System.Diagnostics;

namespace Medientagger.Core;

/// <summary>
/// Installs or updates Ollama from its official GitHub release (setup assistant): the newest
/// "OllamaSetup.exe" is downloaded, checked against the SHA-256 GitHub publishes and against its Authenticode signature
/// (organization exactly "Ollama Inc.", as Ollama's own updater checks), then run silently with the switches Ollama's
/// own updater uses (app/updater/updater_windows.go). Ollama's installer installs per user without
/// administrator rights, ends running Ollama processes before copying and afterwards starts Ollama's tray app with its
/// own autostart (it stays as Ollama sets it up - except after an update over the Medientagger's own server,
/// <see cref="OllamaLauncher.EndInstallerStartedAsync"/>). Never started without the user's confirmation.
/// </summary>
public sealed class OllamaInstaller
{
    public const string AssetName = "OllamaSetup.exe";
    public const string Publisher = "Ollama Inc.";

    /// <summary>The installer runs without a window; this long at most (it is not aborted after that, only no longer awaited).</summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Inno Setup switches: those of Ollama's updater for a silent upgrade, plus /SP- and /NORESTART.</summary>
    public static IReadOnlyList<string> SilentArguments { get; } =
        ["/SP-", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCANCEL", "/CLOSEAPPLICATIONS", "/FORCECLOSEAPPLICATIONS"];

    private static Uri GitHubFeed => new("https://api.github.com/repos/ollama/ollama/releases/latest");

    /// <summary>GitHub's newest Ollama release.</summary>
    public static Uri Feed => GitHubFeed;

    private readonly HttpClient _http;
    private readonly Func<string, bool> _signedByOllama;
    private readonly Func<ProcessStartInfo, Process?> _start;

    public OllamaInstaller(HttpClient http, Func<string, bool>? signedByOllama = null, Func<ProcessStartInfo, Process?>? start = null)
    {
        _http = http;
        _signedByOllama = signedByOllama ?? (path => Authenticode.IsSignedBy(path, Publisher));
        _start = start ?? Process.Start;
    }

    public Task<Release> LatestAsync(CancellationToken ct = default) => Releases.FetchAsync(_http, Feed, n => n == AssetName, ct);

    /// <summary>
    /// Downloads, checks and runs the installer of <paramref name="release"/>; the downloaded file is deleted afterwards.
    /// <paramref name="installing"/> is called when the download is checked and the installer starts (it cannot be
    /// cancelled from then on). Throws <see cref="ReleaseException"/> for anything that was not installed.
    /// </summary>
    public async Task InstallAsync(Release release, IProgress<(long Done, long Total)>? progress = null, Action? installing = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        var asset = release.Asset ?? throw new ReleaseException($"Ollama {release.Tag}: no installer with a checksum in the release");
        var folder = Updates.NewDownloadFolder();
        try
        {
            var file = await Releases.DownloadAsync(_http, asset, folder, progress, ct: ct).ConfigureAwait(false);
            // the checked file cannot be changed until the installer has run (it may still be read and executed)
            using var guard = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!_signedByOllama(file))
            {
                throw new ReleaseException($"{asset.Name} is not validly signed by {Publisher} - not installed");
            }
            ct.ThrowIfCancellationRequested();
            installing?.Invoke();
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = folder };
            foreach (var a in SilentArguments)
            {
                psi.ArgumentList.Add(a);
            }
            using var setup = _start(psi) ?? throw new ReleaseException("the Ollama installer did not start");
            using var limit = new CancellationTokenSource(InstallTimeout); // a started installer is never cancelled half-way
            try
            {
                await setup.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new ReleaseException($"the Ollama installer did not finish within {InstallTimeout.TotalMinutes:0} minutes");
            }
            if (setup.ExitCode != 0)
            {
                throw new ReleaseException($"the Ollama installer ended with exit code {setup.ExitCode}");
            }
        }
        finally
        {
            Updates.DeleteFolder(folder);
        }
    }
}

/// <summary>The version of this program (Directory.Build.props; the same for all its assemblies).</summary>
public static class AppVersion
{
    public static Version Current { get; } = typeof(AppVersion).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>"0.5.0".</summary>
    public static string Text => Current.ToString(3);
}

/// <summary>A newer version of a program than the one installed.</summary>
public sealed record UpdateFound(string Product, Version Installed, Release Latest);

/// <summary>
/// What one check found; <see cref="Errors"/> = feeds that could not be read (English, for the log);
/// <see cref="NoMedientaggerRelease"/> = the Medientagger's feed has no published release yet (404): no newer version,
/// not a failed check.
/// </summary>
public sealed record UpdateResult(IReadOnlyList<UpdateFound> Found, IReadOnlyList<string> Errors, bool NoMedientaggerRelease = false);

/// <summary>
/// The update check (automatically, at most weekly, can be switched off on the setup page): asks the
/// Medientagger's release feed and GitHub's Ollama release for the newest version - plain requests without data of the
/// user. A newer version is only shown; installing needs the user's confirmation and checks the published SHA-256 (and
/// the signature, see <see cref="MedientaggerSignatureRequired"/>).
/// </summary>
public static class Updates
{
    public const string MedientaggerProduct = "Medientagger";
    public const string OllamaProduct = "Ollama";

    public static readonly TimeSpan Interval = TimeSpan.FromDays(7);

    /// <summary>
    /// The Medientagger's own release feed: the "latest release" address of the public repository. GitHub answers 404
    /// until the first release is published (drafts and pre-releases do not count) - no newer version then.
    /// </summary>
    public const string MedientaggerFeed = "https://api.github.com/repos/Liwindo/media-tagger/releases/latest";

    /// <summary>
    /// Setup.exe of the Medientagger must be signed - false until a code signing certificate exists; the checksum is
    /// always required.
    /// </summary>
    public static readonly bool MedientaggerSignatureRequired;

    /// <summary>
    /// The organization (O= of the signing certificate) the Medientagger's Setup.exe must be signed by - empty until a code
    /// signing certificate exists; it is entered together with <see cref="MedientaggerSignatureRequired"/>.
    /// </summary>
    public const string MedientaggerPublisher = "";

    /// <summary>
    /// Whether a downloaded Setup.exe of the Medientagger for <paramref name="version"/> may be started: with the
    /// signature requirement on, only when it is validly signed by <see cref="MedientaggerPublisher"/> - any valid
    /// signature is not enough; a requirement without a publisher refuses every file - and its signed version resource
    /// names this product and <paramref name="version"/> (<see cref="SetupVersionOk"/>: no older signed Setup.exe under a
    /// newer release). Without the requirement the checksum alone decides.
    /// </summary>
    public static bool SetupTrusted(string path, Version version) =>
        SetupTrusted(path, version, MedientaggerSignatureRequired, MedientaggerPublisher, MedientaggerProduct);

    internal static bool SetupTrusted(string path, Version version, bool required, string publisher, string product) =>
        !required || (publisher.Length > 0 && Authenticode.IsSignedBy(path, publisher) && SetupVersionOk(path, product, version));

    /// <summary>
    /// The version resource of <paramref name="path"/> names <paramref name="product"/> (ProductName) and
    /// <paramref name="version"/> (the numeric file version; a fourth part must be 0). False for a file without one.
    /// </summary>
    internal static bool SetupVersionOk(string path, string product, Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        FileVersionInfo info;
        try
        {
            info = FileVersionInfo.GetVersionInfo(path);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        return ProductNameIs(info.ProductName, product)
            && info.FileMajorPart == version.Major && info.FileMinorPart == version.Minor
            && info.FileBuildPart == Math.Max(0, version.Build) && info.FilePrivatePart == Math.Max(0, version.Revision);
    }

    /// <summary>
    /// Whether a ProductName from a version resource is exactly <paramref name="product"/>. Inno Setup writes the strings
    /// of a Setup.exe padded with trailing spaces to a fixed width; only that padding is ignored, nothing else.
    /// </summary>
    internal static bool ProductNameIs(string? name, string product) =>
        name is not null && string.Equals(name.TrimEnd(' ', '\0'), product, StringComparison.Ordinal);

    public static Uri? MedientaggerFeedUri =>
        (MedientaggerFeed.Length > 0 ? new Uri(MedientaggerFeed) : null);

    /// <summary>
    /// "Medientagger-Setup-0.5.1.exe" for release 0.5.1, exactly: the name the build gives the Setup.exe of that version
    /// (not an older one, not the "-test" build of the installer tests or another build attached to the release).
    /// </summary>
    public static bool IsMedientaggerSetup(string name, Version version) =>
        string.Equals(name, SetupName(version), StringComparison.Ordinal);

    /// <summary>"Medientagger-Setup-0.5.1.exe" (three parts; four only when the fourth is set).</summary>
    public static string SetupName(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"Medientagger-Setup-{version.ToString(version.Revision > 0 ? 4 : 3)}.exe";
    }

    /// <summary>Time for a check: never checked, a week since the last one, or the clock went back (more than a day).</summary>
    public static bool Due(DateTimeOffset? last, DateTimeOffset now) =>
        last is not { } l || now - l >= Interval || l - now > TimeSpan.FromDays(1);

    /// <summary>
    /// Asks the feeds; <paramref name="ollamaVersion"/> = the running Ollama's version (null: not running or unknown →
    /// no Ollama check). A feed that fails does not stop the other one.
    /// </summary>
    public static async Task<UpdateResult> CheckAsync(HttpClient http, Version program, Func<CancellationToken, Task<Version?>> ollamaVersion,
        Uri? medientaggerFeed, Uri ollamaFeed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ollamaVersion);
        var found = new List<UpdateFound>();
        var errors = new List<string>();
        var noRelease = false;
        if (medientaggerFeed is not null)
        {
            try
            {
                var r = await Releases.FetchAsync(http, medientaggerFeed, IsMedientaggerSetup, ct).ConfigureAwait(false);
                if (Releases.IsNewer(r.Version, program))
                {
                    found.Add(new UpdateFound(MedientaggerProduct, program, r));
                }
            }
            catch (ReleaseException e) when (e.NotFound)
            {
                noRelease = true; // no published release yet: nothing newer to offer
            }
            catch (Exception e) when (e is ReleaseException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add($"{MedientaggerProduct}: {e.Message}");
            }
        }
        Version? installed = null;
        try
        {
            installed = await ollamaVersion(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            // Ollama not running: nothing to compare
        }
        if (installed is not null)
        {
            try
            {
                var r = await Releases.FetchAsync(http, ollamaFeed, n => n == OllamaInstaller.AssetName, ct).ConfigureAwait(false);
                if (Releases.IsNewer(r.Version, installed))
                {
                    found.Add(new UpdateFound(OllamaProduct, installed, r));
                }
            }
            catch (Exception e) when (e is ReleaseException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                errors.Add($"{OllamaProduct}: {e.Message}");
            }
        }
        return new UpdateResult(found, errors, noRelease);
    }

    /// <summary>
    /// Downloads and checks the Medientagger's Setup.exe and holds it (<see cref="Releases.Hold"/>): the caller starts it
    /// with its pages while holding it (the user sees what it does; it ends the running Medientagger itself with
    /// "--quit"), then disposes it. The file stays until the next start (<see cref="CleanDownloads"/>).
    /// </summary>
    public static async Task<HeldFile> DownloadMedientaggerSetupAsync(HttpClient http, Release release, IProgress<(long Done, long Total)>? progress,
        Func<string, bool> trusted, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(trusted);
        var asset = release.Asset ?? throw new ReleaseException($"Medientagger {release.Tag}: no Setup.exe with a checksum in the release");
        var folder = NewDownloadFolder();
        HeldFile? held = null;
        try
        {
            var file = await Releases.DownloadAsync(http, asset, folder, progress, ct: ct).ConfigureAwait(false);
            held = Releases.Hold(file, asset); // from here on the checked file cannot change until it runs
            if (!trusted(file)) // SetupTrusted: the checksum alone until the signature is required
            {
                throw new ReleaseException($"{asset.Name} is not validly signed - not started");
            }
            return held;
        }
        catch
        {
            held?.Dispose();
            DeleteFolder(folder);
            throw;
        }
    }

    /// <summary>A new private folder for one download in the user's temp folder.</summary>
    public static string NewDownloadFolder() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), DownloadPrefix + Guid.NewGuid().ToString("N")[..12])).FullName;

    /// <summary>Removes download folders older than a day (a started Setup.exe is long finished by then).</summary>
    public static int CleanDownloads(DateTime nowUtc)
    {
        var removed = 0;
        foreach (var dir in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(DownloadPrefix + "*"))
        {
            if (nowUtc - dir.CreationTimeUtc > TimeSpan.FromDays(1) && DeleteFolder(dir.FullName))
            {
                removed++;
            }
        }
        return removed;
    }

    public static bool DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // still in use (e.g. a running Setup.exe): next time
        }
    }

    internal const string DownloadPrefix = "medientagger-download-";

}

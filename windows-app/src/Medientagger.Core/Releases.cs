using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Medientagger.Core;

/// <summary>A download of a release: only with an https address and the SHA-256 the release publishes for it.</summary>
public sealed record ReleaseAsset(string Name, Uri Url, long Size, string Sha256);

/// <summary>A checked download held open for reading (<see cref="Releases.Hold"/>); disposing it releases the file.</summary>
public sealed class HeldFile(string path, FileStream guard) : IDisposable
{
    public string Path { get; } = path;

    public void Dispose() => guard.Dispose();
}

/// <summary>The newest release of a program (<see cref="Asset"/> null: no installer with a checksum - nothing to download).</summary>
public sealed record Release(Version Version, string Tag, ReleaseAsset? Asset);

/// <summary>
/// A download or a release answer that must not be used (wrong size or checksum, unusable answer); <see cref="NotFound"/>:
/// the feed answered 404 (on GitHub: the repository has no published release).
/// </summary>
public sealed class ReleaseException(string message, bool notFound = false) : Exception(message)
{
    public bool NotFound { get; } = notFound;
}

/// <summary>
/// Release answers in the form of GitHub's "latest release" API (Ollama, later the Medientagger's own repository) and
/// downloads checked against the published SHA-256 (field "digest"). Requests carry only a generic
/// User-Agent with the program version - no data of the user.
/// </summary>
public static class Releases
{
    /// <summary>Largest installer accepted (Ollama's is about 1.9 GB).</summary>
    public const long MaxAssetBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>A download that delivers nothing for this long is given up.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Largest release answer read (GitHub's is a few dozen KB).</summary>
    public const int MaxAnswerBytes = 2 * 1024 * 1024;

    /// <summary>For requests to release feeds and downloads: generic User-Agent, no cookies, https redirects only.</summary>
    public static HttpClient CreateClient(Version programVersion, TimeSpan timeout)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = true, MaxAutomaticRedirections = 5 })
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = MaxAnswerBytes,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Medientagger", programVersion.ToString(3)));
        return http;
    }

    /// <summary>"v0.40.16", "0.5.0" → the version; null for anything else (also pre-releases like "v1.0.0-rc1").</summary>
    public static Version? ParseVersion(string? tag)
    {
        var t = tag?.Trim() ?? "";
        if (t.StartsWith('v') || t.StartsWith('V'))
        {
            t = t[1..];
        }
        var parts = t.Split('.');
        if (parts.Length is < 2 or > 4 || parts.Any(p => p.Length == 0 || p.Length > 9 || !p.All(char.IsAsciiDigit)))
        {
            return null;
        }
        var n = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return n.Length switch
        {
            2 => new Version(n[0], n[1], 0),
            3 => new Version(n[0], n[1], n[2]),
            _ => new Version(n[0], n[1], n[2], n[3]),
        };
    }

    /// <summary>Compares only major.minor.build (assembly versions carry a fourth part 0).</summary>
    public static bool IsNewer(Version latest, Version installed) =>
        Normal(latest).CompareTo(Normal(installed)) > 0;

    private static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>
    /// Reads a "latest release" answer. Drafts and pre-releases are refused. The asset is the first whose name
    /// <paramref name="isAsset"/> accepts and that has a plain file name, an https address, a size up to
    /// <see cref="MaxAssetBytes"/> and a "sha256:" digest - otherwise <see cref="Release.Asset"/> is null.
    /// </summary>
    public static Release Parse(string json, Func<string, bool> isAsset)
    {
        ArgumentNullException.ThrowIfNull(isAsset);
        return Parse(json, (name, _) => isAsset(name));
    }

    /// <summary>As <see cref="Parse(string, Func{string, bool})"/>; <paramref name="isAsset"/> also gets the release's version.</summary>
    public static Release Parse(string json, Func<string, Version, bool> isAsset)
    {
        ArgumentNullException.ThrowIfNull(isAsset);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ReleaseException("release answer is not an object");
            }
            if (Bool(root, "draft") || Bool(root, "prerelease"))
            {
                throw new ReleaseException("the newest release is a draft or pre-release");
            }
            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            var version = ParseVersion(tag) ?? throw new ReleaseException($"release tag without a version: \"{Clip(tag)}\"");
            ReleaseAsset? asset = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind == JsonValueKind.Object && Str(a, "name") is { } name && isAsset(name, version) && Asset(a, name) is { } ok)
                    {
                        asset = ok;
                        break;
                    }
                }
            }
            return new Release(version, tag, asset);
        }
        catch (JsonException e)
        {
            throw new ReleaseException("release answer is not valid JSON: " + e.Message);
        }
    }

    private static ReleaseAsset? Asset(JsonElement a, string name)
    {
        if (name.Length > 100 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.'))
        {
            return null;
        }
        // https only; this PC itself (loopback) only for the local test feeds of the UI tests
        if (Str(a, "browser_download_url") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return null;
        }
        if (!a.TryGetProperty("size", out var s) || !s.TryGetInt64(out var size) || size <= 0 || size > MaxAssetBytes)
        {
            return null;
        }
        if (Str(a, "digest") is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal))
        {
            return null; // older releases have no digest: never download without a checksum
        }
        var hex = digest["sha256:".Length..];
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigit) ? new ReleaseAsset(name, uri, size, hex.ToLowerInvariant()) : null;
    }

    /// <summary>Asks the feed for its newest release (see <see cref="Parse(string, Func{string, bool})"/>).</summary>
    public static Task<Release> FetchAsync(HttpClient http, Uri feed, Func<string, bool> isAsset, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(isAsset);
        return FetchAsync(http, feed, (name, _) => isAsset(name), ct);
    }

    /// <summary>Asks the feed for its newest release (see <see cref="Parse(string, Func{string, Version, bool})"/>).</summary>
    public static async Task<Release> FetchAsync(HttpClient http, Uri feed, Func<string, Version, bool> isAsset, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(feed);
        if (feed.Scheme != Uri.UriSchemeHttps && !feed.IsLoopback)
        {
            throw new ReleaseException("release feeds are read over https only");
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ReleaseException($"release feed answered HTTP {(int)response.StatusCode}",
                notFound: response.StatusCode == System.Net.HttpStatusCode.NotFound);
        }
        string text;
        try
        {
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) // the content type names a text encoding that does not exist
        {
            throw new ReleaseException("release answer has an unreadable text encoding: " + e.Message);
        }
        return Parse(text, isAsset);
    }

    /// <summary>
    /// Downloads the asset into <paramref name="folder"/> and checks size and SHA-256 while writing; a file that does
    /// not match is deleted and refused. Returns the path of the checked file.
    /// </summary>
    public static async Task<string> DownloadAsync(HttpClient http, ReleaseAsset asset, string folder,
        IProgress<(long Done, long Total)>? progress = null, TimeSpan? stallTimeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(asset);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, asset.Name);
        var partial = target + ".partial";
        // HttpClient.Timeout ends with the headers: a connection that stops delivering would wait forever otherwise
        var stall = stallTimeout ?? StallTimeout;
        using var alive = CancellationTokenSource.CreateLinkedTokenSource(ct);
        alive.CancelAfter(stall);
        try
        {
            using (var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, alive.Token).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new ReleaseException($"download answered HTTP {(int)response.StatusCode}");
                }
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var source = await response.Content.ReadAsStreamAsync(alive.Token).ConfigureAwait(false))
                await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, alive.Token).ConfigureAwait(false)) > 0)
                    {
                        alive.CancelAfter(stall); // data came: the stall timer starts again
                        done += read;
                        if (done > asset.Size)
                        {
                            throw new ReleaseException($"download is larger than announced ({asset.Size} bytes)");
                        }
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        progress?.Report((done, asset.Size));
                    }
                    if (done != asset.Size)
                    {
                        throw new ReleaseException($"download incomplete ({done} of {asset.Size} bytes)");
                    }
                }
                var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (actual != asset.Sha256)
                {
                    throw new ReleaseException($"checksum of {asset.Name} does not match (expected {asset.Sha256}, got {actual})");
                }
            }
            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ReleaseException($"download stalled: no data for {stall.TotalSeconds:0} s");
        }
        finally
        {
            if (File.Exists(partial))
            {
                File.Delete(partial);
            }
        }
    }

    /// <summary>
    /// Opens a downloaded file for reading and holds it until disposed: from then on nobody can write, replace or delete
    /// it (reading and running stay possible). The content is checked again against size and SHA-256 of
    /// <paramref name="asset"/> through the held handle - what was checked is what stays.
    /// </summary>
    public static HeldFile Hold(string path, ReleaseAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (guard.Length != asset.Size || Convert.ToHexStringLower(SHA256.HashData(guard)) != asset.Sha256)
            {
                throw new ReleaseException($"{asset.Name} changed after the download - not used");
            }
            return new HeldFile(path, guard);
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Clip(string s) => s.Length <= 40 ? s : s[..40] + "…";
}

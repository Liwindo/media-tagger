using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Medientagger.Core;

public class ServerApiException(string message, HttpStatusCode? status = null, Exception? inner = null) : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;
}

public sealed class ServerAuthException(string message) : ServerApiException(message, HttpStatusCode.Unauthorized);

/// <summary>
/// A later block of <see cref="ServerClient.ApplyAsync"/> failed: the server did the earlier ones, their answers are in
/// <see cref="Results"/> (otherwise our tags would stand on the server without a local record).
/// A <see cref="ServerApiException"/>, so every existing handler of server failures still catches it.
/// </summary>
public sealed class PartialApplyException(IReadOnlyList<JsonElement> results, Exception inner)
    : ServerApiException(inner.Message, (inner as ServerApiException)?.Status, inner)
{
    public IReadOnlyList<JsonElement> Results { get; } = results;
}

public sealed record RemoteFile(long Id, long Size, long MTime, string Etag);

public sealed record TagEntry(string Tag, string Source);

/// <summary>
/// The token's owner and server app version (whoami). <see cref="ReportsLanguage"/>: the server app reports the account
/// language (0.3.1+); <see cref="Language"/> is then the Nextcloud code ("de", "de_DE", "en" …) or null when none is chosen.
/// </summary>
public sealed record ServerIdentity(string User, string AppVersion, bool ReportsLanguage, string? Language)
{
    /// <summary>The server app has one token per PC (0.5.0+): <see cref="This"/> and <see cref="Others"/> are known.</summary>
    public bool KnowsDevices { get; init; }

    /// <summary>The PC of this token (null with an older server app).</summary>
    public ServerDevice? This { get; init; }

    /// <summary>The account's other PCs (their tokens) with their last upload of AI data.</summary>
    public IReadOnlyList<ServerDevice> Others { get; init; } = [];

    public void Deconstruct(out string user, out string appVersion) => (user, appVersion) = (User, AppVersion);
}

/// <summary>
/// A PC of the account = one of its tokens (server app 0.5.0+): the token's id, its name (null until the desktop app
/// or the user named it) and when that PC last uploaded AI tags or image texts (null = never).
/// </summary>
public sealed record ServerDevice(long Id, string? Name, DateTimeOffset? LastAiUpload);

public sealed record TagChange(
    [property: JsonPropertyName("fileId")] long FileId,
    [property: JsonPropertyName("add")] IReadOnlyList<string> Add,
    [property: JsonPropertyName("remove")] IReadOnlyList<string> Remove);

public enum TagSource { Ai, Manual }

/// <summary>
/// The text read in a file's images for the server's private text search (server app 0.4.0+), or a file's description;
/// "" removes it. <paramref name="Source"/> only for descriptions (server app 1.0.0+, <see cref="ITagServer.DescriptionSourcesSupportedAsync"/>):
/// "manual" = the user's own sentence; not sent when null (the server takes "ai").
/// </summary>
public sealed record TextChange(
    [property: JsonPropertyName("fileId")] long FileId,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("source"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null)
{
    /// <summary>The source of the user's own sentence.</summary>
    public const string Manual = "manual";
}

/// <summary>The server app has no text endpoint (older than 0.4.0): tags work, image texts are not uploaded.</summary>
public sealed class TextsNotSupportedException() : ServerApiException("texts/apply: the server app is older than 0.4.0 (no image texts)", HttpStatusCode.NotFound);

/// <summary>The server app has no description endpoint (older than 0.6.0): tags and texts work, descriptions are not uploaded.</summary>
public sealed class DescriptionsNotSupportedException()
    : ServerApiException("descriptions/apply: the server app is older than 0.6.0 (no descriptions)", HttpStatusCode.NotFound);

/// <summary>The part of the server API the tag upload needs (fake in tests).</summary>
public interface ITagServer
{
    Task<IReadOnlyDictionary<string, RemoteFile?>> ResolveAsync(IEnumerable<string> paths, CancellationToken ct = default);

    Task<IReadOnlyDictionary<long, IReadOnlyList<TagEntry>>> QueryAsync(IEnumerable<long> fileIds, CancellationToken ct = default);

    Task<IReadOnlyList<JsonElement>> ApplyAsync(IReadOnlyList<TagChange> changes, TagSource source, CancellationToken ct = default);

    /// <summary>False when the server app is known to be too old for image texts (see <see cref="ApplyTextsAsync"/>).</summary>
    bool TextsSupported { get; }

    /// <summary>
    /// Stores or removes image texts. Result per file id: "stored", "removed", "unchanged" or "not_accessible".
    /// Throws <see cref="TextsNotSupportedException"/> when the server app is older than 0.4.0.
    /// </summary>
    Task<IReadOnlyDictionary<long, string>> ApplyTextsAsync(IReadOnlyList<TextChange> texts, CancellationToken ct = default);

    /// <summary>False when the server app is known to be too old for descriptions (see <see cref="ApplyDescriptionsAsync"/>).</summary>
    bool DescriptionsSupported { get; }

    /// <summary>
    /// Stores or removes ("") the one-sentence descriptions; results as for <see cref="ApplyTextsAsync"/>.
    /// Throws <see cref="DescriptionsNotSupportedException"/> when the server app is older than 0.6.0.
    /// </summary>
    Task<IReadOnlyDictionary<long, string>> ApplyDescriptionsAsync(IReadOnlyList<TextChange> descriptions, CancellationToken ct = default);

    /// <summary>
    /// The server app tells the user's own sentences from those of the models (1.0.0+, feature "descriptionSources" in
    /// whoami). Without it an own sentence would be stored as one of the models - and go with "remove all AI data".
    /// </summary>
    Task<bool> DescriptionSourcesSupportedAsync(CancellationToken ct = default);
}

/// <summary>
/// Client for the 'medientagger' Nextcloud app API.
/// Security properties (covered by tests):
/// https only with certificate validation; only the app endpoints below the configured server URL
/// (allowlist); redirects never followed (could carry the token to another host); no proxy, no cookies;
/// the token is only ever in a request header - never in URLs, exceptions or ToString(); 401 is not retried
/// (would feed the server's brute-force throttle), and a token the server rejected is not sent again in this process
/// (see <see cref="WasRejected"/>).
/// </summary>
public sealed partial class ServerClient : ITagServer, IDisposable
{
    /// <summary>
    /// SHA-256 fingerprints of tokens the server rejected (401) in this process. Every rejection counts as a failed login
    /// in Nextcloud's brute-force protection (the server app registers it; repeated rejections get the user's
    /// IP throttled), so a rejected token is never sent again - not by the overview, the background or the next batch of
    /// a run, and not by the connection check. <see cref="Forgive"/> (saving the token again in the setup) allows one
    /// new attempt; a restart of the program also does.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Rejected = new(StringComparer.Ordinal);

    private static string Fingerprint(string token) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));

    /// <summary>The server rejected this token earlier in this process: requests with it fail without being sent.</summary>
    public static bool WasRejected(string token) => Rejected.ContainsKey(Fingerprint(token));

    /// <summary>The user saved the token (again): it may be tried once more.</summary>
    public static void Forgive(string token) => Rejected.TryRemove(Fingerprint(token), out _);

    public const string ApiPrefix = "/ocs/v2.php/apps/medientagger/api/v1/";
    public const string TokenHeader = "X-Medientagger-Token";
    public const int MaxPaths = 500, MaxFileIds = 1000, MaxChanges = 500, MaxTexts = 500;

    private static readonly Dictionary<string, HttpMethod> Endpoints = new(StringComparer.Ordinal)
    {
        ["whoami"] = HttpMethod.Get,
        ["resolve"] = HttpMethod.Post,
        ["tags/query"] = HttpMethod.Post,
        ["tags/apply"] = HttpMethod.Post,
        ["texts/apply"] = HttpMethod.Post,
        ["descriptions/apply"] = HttpMethod.Post,
        ["device"] = HttpMethod.Post,
    };

    /// <summary>
    /// Servers (base URL) whose app answered texts/apply with 404 (older than 0.4.0), and when. Not asked again for
    /// <see cref="TextsRetryAfter"/>, so a run does not send a useless request with every batch; after an update of the
    /// server app the texts follow without a restart of the program.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> NoTexts = new(StringComparer.Ordinal);

    public static readonly TimeSpan TextsRetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>The same for descriptions/apply (server app older than 0.6.0), asked again after <see cref="TextsRetryAfter"/>.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> NoDescriptions = new(StringComparer.Ordinal);

    /// <summary>Per server: whether whoami lists "descriptionSources", and when it was asked (a "no" is asked again after <see cref="TextsRetryAfter"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Supported, DateTimeOffset At)> DescriptionSources =
        new(StringComparer.Ordinal);
    private static readonly HashSet<HttpStatusCode> RetryStatus =
        [HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout];

    private readonly Uri _base;
    private readonly string _token;
    private readonly HttpClient _http;
    private readonly int _retries;
    private readonly TimeSpan _backoff;
    private readonly TimeProvider _time;

    public ServerClient(Uri serverUrl, string token, HttpMessageHandler? handler = null, int retries = 3, TimeSpan? backoff = null,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _base = AppConfig.ValidateServerUrl(serverUrl.ToString());
        if (!TokenVault.IsValidToken(token))
        {
            throw new ArgumentException("malformed token", nameof(token));
        }
        _token = token;
        _retries = retries;
        _backoff = backoff ?? TimeSpan.FromSeconds(1);
        _http = new HttpClient(handler ?? CreateDefaultHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(120) };
    }

    public static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    public override string ToString() => $"ServerClient({_base}, token=***)";

    public void Dispose() => _http.Dispose();

    // ---- API ---------------------------------------------------------------------------------

    /// <summary>
    /// Reads the data of an answer: a shape we do not expect - a missing field, another kind of value, a
    /// number that is no integer or does not fit, a key that is no number - becomes the same "unexpected response" as an
    /// unreadable envelope, so the handlers of server failures catch it instead of the general error dialog.
    /// </summary>
    private static T Read<T>(string endpoint, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is FormatException or OverflowException or KeyNotFoundException or InvalidOperationException or JsonException)
        {
            throw new ServerApiException($"{endpoint}: unexpected response ({e.GetType().Name})", null, e);
        }
    }

    public async Task<ServerIdentity> WhoAmIAsync(CancellationToken ct = default)
    {
        var d = await CallAsync("whoami", null, ct).ConfigureAwait(false);
        return Read("whoami", () =>
        {
            // "language" (server app 0.3.1+): the Nextcloud account's language, null = none chosen; missing = older server app.
            var reports = d.TryGetProperty("language", out var lang);
            var code = reports && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null;
            if (code is not null && !LanguageCode().IsMatch(code))
            {
                (reports, code) = (false, null); // malformed: ignored, the last known value stays
            }
            var identity = new ServerIdentity(d.GetProperty("user").GetString() ?? "", d.GetProperty("appVersion").GetString() ?? "", reports, code);
            // "devices" (server app 0.5.0+): one token per PC, this PC and the other ones
            if (!d.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array
                || !features.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "devices"))
            {
                return identity;
            }
            var me = d.GetProperty("device");
            return identity with
            {
                KnowsDevices = true,
                This = me.ValueKind == JsonValueKind.Null ? null : Device(me, withUpload: false),
                Others = [.. d.GetProperty("otherDevices").EnumerateArray().Select(o => Device(o, withUpload: true))],
            };
        });
    }

    /// <summary>
    /// A PC of the whoami answer; the name only as display text (control characters out, at most 64 characters). A name
    /// or time of another kind is an unexpected answer - never read as "no upload", which would hide an analysing PC.
    /// </summary>
    private static ServerDevice Device(JsonElement e, bool withUpload)
    {
        var n = e.GetProperty("name");
        var name = n.ValueKind == JsonValueKind.Null ? null : DeviceName.Clean(n.GetString());
        DateTimeOffset? upload = null;
        if (withUpload && e.GetProperty("lastAiUpload") is { ValueKind: not JsonValueKind.Null } t)
        {
            upload = DateTimeOffset.FromUnixTimeSeconds(t.GetInt64());
        }
        return new ServerDevice(e.GetProperty("id").GetInt64(), name, upload);
    }

    /// <summary>
    /// Names this token's PC on the server while it has no name (a name the user gave in the Nextcloud settings stays).
    /// Answers the name the PC has afterwards. Server app 0.5.0+ (<see cref="ServerIdentity.KnowsDevices"/>).
    /// </summary>
    public async Task<string?> NameDeviceAsync(string name, CancellationToken ct = default)
    {
        var d = await CallAsync("device", new { name }, ct).ConfigureAwait(false);
        return Read("device", () => d.GetProperty("name") is { ValueKind: JsonValueKind.Null } ? null : DeviceName.Clean(d.GetProperty("name").GetString()));
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z]{2,3}(_[A-Za-z0-9]{2,8})?$")]
    private static partial System.Text.RegularExpressions.Regex LanguageCode();

    public async Task<IReadOnlyDictionary<string, RemoteFile?>> ResolveAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var result = new Dictionary<string, RemoteFile?>(StringComparer.Ordinal);
        foreach (var chunk in paths.Chunk(MaxPaths))
        {
            var d = await CallAsync("resolve", new { paths = chunk }, ct).ConfigureAwait(false);
            Read("resolve", () =>
            {
                foreach (var p in d.GetProperty("files").EnumerateObject())
                {
                    var v = p.Value;
                    result[p.Name] = v.ValueKind == JsonValueKind.Null ? null : new RemoteFile(
                        v.GetProperty("id").GetInt64(), v.GetProperty("size").GetInt64(), v.GetProperty("mtime").GetInt64(), v.GetProperty("etag").GetString() ?? "");
                }
                return true;
            });
        }
        return result;
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<TagEntry>>> QueryAsync(IEnumerable<long> fileIds, CancellationToken ct = default)
    {
        var result = new Dictionary<long, IReadOnlyList<TagEntry>>();
        foreach (var chunk in fileIds.Chunk(MaxFileIds))
        {
            var d = await CallAsync("tags/query", new { fileIds = chunk }, ct).ConfigureAwait(false);
            Read("tags/query", () =>
            {
                if (d.GetProperty("tags") is { ValueKind: JsonValueKind.Object } tags)
                {
                    foreach (var p in tags.EnumerateObject())
                    {
                        result[long.Parse(p.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture)] = [.. p.Value.EnumerateArray()
                            .Select(t => new TagEntry(t.GetProperty("tag").GetString() ?? "", t.GetProperty("source").GetString() ?? ""))];
                    }
                }
                return true;
            });
        }
        return result;
    }

    public async Task<IReadOnlyList<JsonElement>> ApplyAsync(IReadOnlyList<TagChange> changes, TagSource source, CancellationToken ct = default)
    {
        var results = new List<JsonElement>();
        foreach (var chunk in changes.Chunk(MaxChanges))
        {
            List<JsonElement> answered;
            try
            {
                var d = await CallAsync("tags/apply", new { changes = chunk, source = source == TagSource.Ai ? "ai" : "manual" }, ct).ConfigureAwait(false);
                answered = Read("tags/apply", () => ApplyResults(d));
            }
            catch (Exception e) when (results.Count > 0 && e is ServerApiException or HttpRequestException or OperationCanceledException)
            {
                throw new PartialApplyException(results, e);
            }
            results.AddRange(answered);
        }
        return results;
    }

    /// <summary>
    /// The results of tags/apply in the shape every caller reads: an object per file with an integer "fileId" and,
    /// where present, lists of texts "added", "removed" and "unchanged" - anything else is an unexpected response.
    /// </summary>
    private static List<JsonElement> ApplyResults(JsonElement d)
    {
        var list = new List<JsonElement>();
        foreach (var r in d.GetProperty("results").EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object || !r.GetProperty("fileId").TryGetInt64(out _))
            {
                throw new FormatException("result without an integer fileId");
            }
            foreach (var name in (string[])["added", "removed", "unchanged"])
            {
                if (r.TryGetProperty(name, out var texts) && (texts.ValueKind != JsonValueKind.Array || texts.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
                {
                    throw new FormatException($"\"{name}\" is not a list of texts");
                }
            }
            list.Add(r);
        }
        return list;
    }

    public bool TextsSupported => !NoTexts.TryGetValue(_base.ToString(), out var since) || _time.GetUtcNow() - since >= TextsRetryAfter;

    public bool DescriptionsSupported =>
        !NoDescriptions.TryGetValue(_base.ToString(), out var since) || _time.GetUtcNow() - since >= TextsRetryAfter;

    public Task<IReadOnlyDictionary<long, string>> ApplyTextsAsync(IReadOnlyList<TextChange> texts, CancellationToken ct = default) =>
        ApplyTextLikeAsync("texts/apply", texts, chunk => new { texts = chunk }, NoTexts, () => new TextsNotSupportedException(), ct);

    public Task<IReadOnlyDictionary<long, string>> ApplyDescriptionsAsync(IReadOnlyList<TextChange> descriptions, CancellationToken ct = default) =>
        ApplyTextLikeAsync("descriptions/apply", descriptions, chunk => new { descriptions = chunk }, NoDescriptions,
            () => new DescriptionsNotSupportedException(), ct);

    public async Task<bool> DescriptionSourcesSupportedAsync(CancellationToken ct = default)
    {
        var key = _base.ToString();
        if (DescriptionSources.TryGetValue(key, out var known) && (known.Supported || _time.GetUtcNow() - known.At < TextsRetryAfter))
        {
            return known.Supported;
        }
        var d = await CallAsync("whoami", null, ct).ConfigureAwait(false);
        var supported = Read("whoami", () => d.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array
            && features.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "descriptionSources"));
        DescriptionSources[key] = (supported, _time.GetUtcNow());
        return supported;
    }

    /// <summary>
    /// texts/apply and descriptions/apply: blocks of <see cref="MaxTexts"/>; a 404 (route unknown = older server app) is
    /// remembered per server in <paramref name="unsupported"/> and thrown as <paramref name="tooOld"/>. When a later block
    /// fails, the answers of the earlier ones come with a <see cref="PartialApplyException"/> (as for tags).
    /// </summary>
    private async Task<IReadOnlyDictionary<long, string>> ApplyTextLikeAsync(string endpoint, IReadOnlyList<TextChange> items,
        Func<TextChange[], object> body, System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> unsupported,
        Func<ServerApiException> tooOld, CancellationToken ct)
    {
        var results = new Dictionary<long, string>();
        var answers = new List<JsonElement>();
        foreach (var chunk in items.Chunk(MaxTexts))
        {
            List<JsonElement> answered;
            try
            {
                var d = await CallAsync(endpoint, body(chunk), ct).ConfigureAwait(false);
                // every answer read here, so that an unreadable one fails this block and not the recording of the earlier ones
                answered = Read(endpoint, () =>
                {
                    var list = d.GetProperty("results").EnumerateArray().ToList();
                    foreach (var r in list)
                    {
                        _ = (r.GetProperty("fileId").GetInt64(), r.GetProperty("result").GetString());
                    }
                    return list;
                });
            }
            catch (ServerApiException e) when (e.Status == HttpStatusCode.NotFound && e is not ServerAuthException)
            {
                unsupported[_base.ToString()] = _time.GetUtcNow(); // route unknown: the server app is too old
                throw tooOld();
            }
            catch (Exception e) when (answers.Count > 0 && e is ServerApiException or HttpRequestException or OperationCanceledException)
            {
                throw new PartialApplyException(answers, e);
            }
            unsupported.TryRemove(_base.ToString(), out _);
            foreach (var r in answered)
            {
                results[r.GetProperty("fileId").GetInt64()] = r.GetProperty("result").GetString() ?? "";
                answers.Add(r);
            }
        }
        return results;
    }

    // ---- transport ---------------------------------------------------------------------------

    internal Uri BuildUri(string endpoint)
    {
        if (!Endpoints.ContainsKey(endpoint))
        {
            throw new ArgumentException($"endpoint not allowed: {endpoint}", nameof(endpoint));
        }
        var uri = new Uri(_base.ToString().TrimEnd('/') + ApiPrefix + endpoint + "?format=json");
        // Defense in depth: must stay on the configured host and below the API prefix.
        var basePath = _base.AbsolutePath.TrimEnd('/');
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Authority != _base.Authority
            || !uri.AbsolutePath.StartsWith(basePath + ApiPrefix, StringComparison.Ordinal) || uri.AbsolutePath.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("URL left the allowed API scope", nameof(endpoint));
        }
        return uri;
    }

    private async Task<JsonElement> CallAsync(string endpoint, object? payload, CancellationToken ct)
    {
        var uri = BuildUri(endpoint);
        if (WasRejected(_token))
        {
            throw new ServerAuthException("Token was rejected by the server before - not sent again until it is saved again");
        }
        ServerApiException? last = null;
        for (var attempt = 0; attempt <= _retries; attempt++)
        {
            using var req = new HttpRequestMessage(Endpoints[endpoint], uri);
            req.Headers.TryAddWithoutValidation(TokenHeader, _token);
            req.Headers.TryAddWithoutValidation("OCS-APIRequest", "true");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (payload is not null)
            {
                req.Content = JsonContent.Create(payload);
            }
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                last = new ServerApiException($"{endpoint}: network error ({e.HttpRequestError})");
                await DelayAsync(attempt, null, ct).ConfigureAwait(false);
                continue;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new ServerApiException($"{endpoint}: timeout");
                await DelayAsync(attempt, null, ct).ConfigureAwait(false);
                continue;
            }
            using (resp)
            {
                if (RetryStatus.Contains(resp.StatusCode) && attempt < _retries)
                {
                    last = new ServerApiException($"{endpoint}: HTTP {(int)resp.StatusCode}", resp.StatusCode);
                    await DelayAsync(attempt, resp.Headers.RetryAfter?.Delta, ct).ConfigureAwait(false);
                    continue;
                }
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    Rejected[Fingerprint(_token)] = 0; // never again in this process (brute-force protection, see Rejected)
                }
                return await ParseAsync(endpoint, resp, ct).ConfigureAwait(false);
            }
        }
        throw last ?? new ServerApiException($"{endpoint}: failed");
    }

    private Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken ct)
    {
        var delay = TimeSpan.FromTicks(_backoff.Ticks * (1L << attempt));
        if (retryAfter is { } ra && ra > delay)
        {
            delay = ra < TimeSpan.FromSeconds(60) ? ra : TimeSpan.FromSeconds(60);
        }
        return delay > TimeSpan.Zero ? Task.Delay(delay, ct) : Task.CompletedTask;
    }

    private static async Task<JsonElement> ParseAsync(string endpoint, HttpResponseMessage resp, CancellationToken ct)
    {
        var code = (int)resp.StatusCode;
        if (code is >= 300 and < 400)
        {
            throw new ServerApiException($"{endpoint}: unexpected redirect (HTTP {code}) - not followed", resp.StatusCode);
        }
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ServerAuthException("Token rejected by server (unknown, revoked, or user disabled)");
        }
        JsonElement data;
        try
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            data = doc.RootElement.GetProperty("ocs").GetProperty("data").Clone();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ServerApiException($"{endpoint}: unexpected response (HTTP {code}, not OCS JSON)", resp.StatusCode);
        }
        if (resp.StatusCode != HttpStatusCode.OK)
        {
            var msg = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? $" - {m.GetString()}" : "";
            throw new ServerApiException($"{endpoint}: HTTP {code}{msg}", resp.StatusCode);
        }
        return data;
    }
}

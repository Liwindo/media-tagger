using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Medientagger.Core;

/// <summary>What went wrong in a <see cref="VisionException"/>.</summary>
public enum VisionFailure
{
    /// <summary>The answer cannot be used (empty, cut off, not the expected JSON, no logprobs).</summary>
    Answer,

    /// <summary>Ollama answered with an error status; its own message is in <see cref="VisionException.OllamaError"/>.</summary>
    Server,

    /// <summary>The request does not fit into the model's context: Ollama refused it or would cut it.</summary>
    Context,
}

public sealed class VisionException : Exception
{
    public VisionException(string message)
        : this(message, VisionFailure.Answer)
    {
    }

    public VisionException(string message, VisionFailure kind, int? status = null, string? ollamaError = null)
        : base(message)
    {
        Kind = kind;
        Status = status;
        OllamaError = ollamaError;
    }

    public VisionFailure Kind { get; }

    /// <summary>The HTTP status of an error answer (<see cref="VisionFailure.Server"/>); null otherwise.</summary>
    public int? Status { get; }

    /// <summary>Ollama's own error message, shortened; null if it sent none.</summary>
    public string? OllamaError { get; }
}

/// <summary>Time Ollama took to load a model before the first file.</summary>
public sealed record ModelLoad(string Model, TimeSpan Took);

public sealed record TagSuggestion(IReadOnlyList<string> Tags, string? Description);

/// <summary>A model download failed (Ollama's error, a broken answer or no progress for too long).</summary>
public sealed class ModelPullException(string message) : Exception(message);

/// <summary>Progress of a model download: Ollama's status text and the bytes of the part being downloaded (0/0 = none).</summary>
public sealed record PullProgress(string Status, long Completed, long Total);

/// <summary>
/// Minimal Ollama client. Images only ever go to a loopback Ollama. Every request has hard limits so
/// nothing can run (or hold the GPU) indefinitely.
/// </summary>
public sealed class OllamaClient : IDisposable, IModelHost
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Limit for loading a model (<see cref="LoadAsync"/>): from a slow disk or under memory pressure a load takes
    /// minutes, the answers themselves seconds - so the load has a limit of its own and <see cref="RequestTimeout"/> is
    /// for answers only. Ollama gives up by itself after 5 minutes without progress.
    /// </summary>
    public static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(10);

    public const int MaxOutputTokens = 400;   // JSON with <= 15 tags + one sentence needs far less
    public const int ContextTokens = 8192;    // one image + prompt; default 32k per model filled 24 GB VRAM
    public const string KeepAliveRun = "5m";  // keep loaded between images during a run (one-off checks call UnloadAsync)

    private readonly HttpClient _http;
    private readonly HttpClient _load;

    public OllamaClient(string host, HttpMessageHandler? handler = null)
    {
        var uri = AppConfig.ValidateOllamaHost(host);
        var h = handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
        _http = new HttpClient(h, true)
        {
            BaseAddress = uri,
            Timeout = RequestTimeout,
        };
        _load = new HttpClient(h, false) // the same connection pool, only the longer limit
        {
            BaseAddress = uri,
            Timeout = LoadTimeout,
        };
    }

    public TimeSpan Timeout => _http.Timeout;

    /// <summary>What the answers of this client took (for the log at the end of a run).</summary>
    public OllamaStats Stats { get; } = new();

    public void Dispose()
    {
        _load.Dispose();
        _http.Dispose();
    }

    /// <summary>
    /// Loads a model ("POST /api/generate" without a prompt) with the context size of the analysis requests, so they do
    /// not load it again; limited by <see cref="LoadTimeout"/>. Returns the time the load took (Ollama's
    /// "load_duration", else the time of the request). An error answer is a <see cref="VisionException"/>.
    /// </summary>
    public async Task<TimeSpan> LoadAsync(string model, CancellationToken ct = default)
    {
        var body = new JsonObject
        {
            ["model"] = AppConfig.ValidateModel(model), // before any request: cloud models never get one
            ["keep_alive"] = KeepAliveRun,
            ["options"] = new JsonObject { ["num_ctx"] = ContextTokens },
        };
        var sw = Stopwatch.StartNew();
        using var resp = await _load.PostAsJsonAsync(new Uri("/api/generate", UriKind.Relative), body, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw ServerError(model, resp.StatusCode, text);
        }
        var took = sw.Elapsed;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (Nanoseconds(doc.RootElement, "load_duration") is { } ns)
            {
                took = ns;
            }
        }
        catch (JsonException)
        {
            // no usable answer body: the time of the request stands
        }
        Stats.Load(model, took);
        return took;
    }

    private static TimeSpan? Nanoseconds(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.TryGetInt64(out var ns) && ns >= 0
            ? TimeSpan.FromTicks(ns / 100)
            : null;

    /// <summary>An error answer of Ollama as a <see cref="VisionException"/>: a request too long for the context gets its own kind.</summary>
    internal static VisionException ServerError(string model, HttpStatusCode status, string body)
    {
        var message = OllamaMessage(body);
        var context = message is not null && (message.Contains("context length", StringComparison.OrdinalIgnoreCase)
                                               || message.Contains("context window", StringComparison.OrdinalIgnoreCase)
                                               || message.Contains("context size", StringComparison.OrdinalIgnoreCase));
        return new VisionException($"{model}: HTTP {(int)status}{(message is null ? "" : " – " + message)}",
            context ? VisionFailure.Context : VisionFailure.Server, (int)status, message);
    }

    /// <summary>The installed models ("GET /api/tags"). An answer that cannot be used is an <see cref="HttpRequestException"/>.</summary>
    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<string>>("/api/tags", r => [.. r.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("model").GetString() ?? "")], ct);

    /// <summary>
    /// The models Ollama holds in memory now ("GET /api/ps" → models[].model; an answer without a list means none). An
    /// answer that cannot be used is an <see cref="HttpRequestException"/>.
    /// </summary>
    public Task<IReadOnlyList<string>> LoadedModelsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<string>>("/api/ps", r => r.GetProperty("models") is { ValueKind: JsonValueKind.Array } models
            ? [.. models.EnumerateArray().Select(m => m.GetProperty("model").GetString() ?? "").Where(n => n.Length > 0)]
            : [], ct);

    /// <summary>
    /// How much of each loaded model lies in graphics memory ("GET /api/ps" → models[].size_vram; 0: on the processor); a
    /// model without the field is left out. An answer that cannot be used is an <see cref="HttpRequestException"/>.
    /// </summary>
    public Task<IReadOnlyDictionary<string, long>> GraphicsMemoryAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyDictionary<string, long>>("/api/ps", r =>
        {
            var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
            if (r.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in models.EnumerateArray())
                {
                    if (m.TryGetProperty("model", out var n) && n.GetString() is { Length: > 0 } name
                        && m.TryGetProperty("size_vram", out var v) && v.TryGetInt64(out var bytes) && bytes >= 0)
                    {
                        sizes[name] = bytes;
                    }
                }
            }
            return sizes;
        }, ct);

    /// <summary>
    /// The installed models with Ollama's digest of each ("GET /api/tags" → models[].model / .digest); a model
    /// without a usable digest is left out. An answer that cannot be used is an <see cref="HttpRequestException"/>.
    /// </summary>
    public Task<IReadOnlyDictionary<string, string>> ListModelDigestsAsync(CancellationToken ct = default) =>
        GetAsync<IReadOnlyDictionary<string, string>>("/api/tags", r =>
        {
            var digests = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var m in r.GetProperty("models").EnumerateArray())
            {
                var name = m.GetProperty("model").GetString();
                if (!string.IsNullOrEmpty(name) && m.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String
                    && ModelIdentity.Normalize(d.GetString()) is { } digest)
                {
                    digests[name] = digest;
                }
            }
            return digests;
        }, ct);

    /// <summary>
    /// Expert mode: the installed models that understand images - "GET /api/tags", then "POST /api/show" for each,
    /// whose "capabilities" name "vision". Cloud models and names <see cref="AppConfig.ValidateModel"/> refuses are never
    /// offered (and never asked about). Sorted by name. An answer that cannot be used is an <see cref="HttpRequestException"/>.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListVisionModelsAsync(CancellationToken ct = default)
    {
        var vision = new List<string>();
        foreach (var name in (await ListModelsAsync(ct).ConfigureAwait(false)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            try
            {
                AppConfig.ValidateModel(name);
            }
            catch (ConfigException)
            {
                continue; // a cloud model or an odd name: images stay local
            }
            if ((await CapabilitiesAsync(name, ct).ConfigureAwait(false)).Contains("vision"))
            {
                vision.Add(name);
            }
        }
        return vision;
    }

    /// <summary>
    /// What Ollama says a model can do ("POST /api/show" → "capabilities": ["completion", "vision"]); empty if it names
    /// nothing (an older Ollama). An answer that cannot be used is an <see cref="HttpRequestException"/>.
    /// </summary>
    public async Task<IReadOnlySet<string>> CapabilitiesAsync(string model, CancellationToken ct = default)
    {
        var body = new JsonObject { ["model"] = AppConfig.ValidateModel(model) }; // before any request: cloud models never get one
        using var resp = await _http.PostAsJsonAsync(new Uri("/api/show", UriKind.Relative), body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string text;
        try
        {
            text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) // the content type names a text encoding that does not exist
        {
            throw Unusable("/api/show", e);
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in caps.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String))
                {
                    set.Add(c.GetString()!);
                }
            }
            return set;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw Unusable("/api/show", e);
        }
    }

    /// <summary>The version of the running Ollama ("GET /api/version" → {"version": "0.40.15"}); null if it reports none.</summary>
    public Task<Version?> VersionAsync(CancellationToken ct = default) =>
        GetAsync("/api/version", r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
            ? Releases.ParseVersion(v.GetString())
            : null, ct);

    /// <summary>
    /// Asks Ollama and reads its JSON answer: an answer that cannot be used - not JSON, another shape (a
    /// newer Ollama, an error object, another program on the port), a text encoding that does not exist - becomes an
    /// <see cref="HttpRequestException"/> ("invalid response"), the failure every caller handles as "Ollama does not answer".
    /// </summary>
    private async Task<T> GetAsync<T>(string path, Func<JsonElement, T> read, CancellationToken ct)
    {
        string text;
        try
        {
            text = await _http.GetStringAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) // the content type names a text encoding that does not exist
        {
            throw Unusable(path, e);
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            return read(doc.RootElement);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Unusable(path, e);
        }
    }

    private static HttpRequestException Unusable(string path, Exception e) =>
        new(HttpRequestError.InvalidResponse, $"Ollama {path}: unexpected answer ({e.GetType().Name})", e);

    /// <summary>One-off model check (diagnosis): free keywords in the tag language, not limited to the vocabulary.</summary>
    public async Task<TagSuggestion> SuggestTagsAsync(string model, byte[] jpeg, string language, object? keepAlive = null, CancellationToken ct = default)
    {
        var prompts = ModelPrompts.For(language);
        model = AppConfig.ValidateModel(model); // before any request: cloud models never get one
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = prompts.CheckPrompt,
                ["images"] = new JsonArray(Convert.ToBase64String(jpeg)),
            }),
            ["format"] = prompts.CheckSchema(),
            ["stream"] = false,
            ["think"] = false,
            ["keep_alive"] = JsonValue.Create(keepAlive ?? KeepAliveRun),
            ["options"] = new JsonObject
            {
                ["temperature"] = 0,
                ["seed"] = 42,
                ["num_ctx"] = ContextTokens,
                ["num_predict"] = MaxOutputTokens,
            },
        };
        using var resp = await _http.PostAsJsonAsync(new Uri("/api/chat", UriKind.Relative), body, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw ServerError(model, resp.StatusCode, text);
        }
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var content = root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() : null;
        var doneReason = root.TryGetProperty("done_reason", out var dr) ? dr.GetString() : null;
        return ParseAnswer(model, content, doneReason);
    }

    /// <summary>Stage 1: one answer constrained by a JSON schema; returns the parsed JSON content.</summary>
    public async Task<JsonDocument> AskJsonAsync(string model, IReadOnlyList<byte[]> jpegs, string prompt, JsonObject schema, CancellationToken ct = default)
    {
        var body = ChatBody(model, jpegs, prompt, MaxOutputTokens);
        body["format"] = schema.DeepClone();
        using var doc = await PostChatAsync(model, body, MaxOutputTokens, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        var content = root.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c) ? c.GetString() : null;
        var doneReason = root.TryGetProperty("done_reason", out var dr) ? dr.GetString() : null;
        if (string.IsNullOrWhiteSpace(content) || doneReason == "length")
        {
            throw new VisionException($"{model}: empty or cut-off answer (done_reason={doneReason})");
        }
        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            throw new VisionException($"{model}: answer is not valid JSON");
        }
    }

    /// <summary>
    /// Stage 2: probability that the model's first answer token means yes ("Ja", "Yes"; <see cref="ModelPrompts.YesTokens"/>), from Ollama's logprobs.
    /// Fails closed: no logprobs in the answer -> exception (the caller then sets no tag).
    /// </summary>
    public async Task<double> YesProbabilityAsync(string model, byte[] jpeg, string question, CancellationToken ct = default)
    {
        var body = ChatBody(model, [jpeg], question, YesNoTokens);
        body["logprobs"] = true;
        body["top_logprobs"] = 10;
        using var doc = await PostChatAsync(model, body, YesNoTokens, ct).ConfigureAwait(false);
        return YesProbability(model, doc.RootElement);
    }

    internal static double YesProbability(string model, JsonElement root)
    {
        if (!root.TryGetProperty("logprobs", out var lp) || lp.ValueKind != JsonValueKind.Array || lp.GetArrayLength() == 0
            || !lp[0].TryGetProperty("top_logprobs", out var top) || top.ValueKind != JsonValueKind.Array)
        {
            throw new VisionException($"{model}: answer without logprobs");
        }
        var p = 0.0;
        foreach (var alt in top.EnumerateArray())
        {
            var token = (alt.GetProperty("token").GetString() ?? "").Trim().ToLowerInvariant();
            if (ModelPrompts.YesTokens.Contains(token))
            {
                p += Math.Exp(alt.GetProperty("logprob").GetDouble());
            }
        }
        return Math.Clamp(p, 0, 1);
    }

    private static JsonObject ChatBody(string model, IReadOnlyList<byte[]> jpegs, string prompt, int maxTokens) => new()
    {
        ["model"] = AppConfig.ValidateModel(model), // before any request: cloud models never get one
        ["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["content"] = prompt,
            ["images"] = new JsonArray([.. jpegs.Select(j => (JsonNode)Convert.ToBase64String(j))]),
        }),
        ["stream"] = false,
        ["think"] = false,
        ["keep_alive"] = KeepAliveRun,
        ["options"] = new JsonObject
        {
            ["temperature"] = 0,
            ["seed"] = 42,
            ["num_ctx"] = ContextTokens,
            ["num_predict"] = maxTokens,
        },
    };

    /// <summary>Answer tokens of a yes/no question (its probability comes from the first token's logprobs).</summary>
    public const int YesNoTokens = 2;

    /// <summary>Pause before the single retry after a server error (seen once in the trial run, not reproducible).</summary>
    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    private async Task<JsonDocument> PostChatAsync(string model, JsonObject body, int maxTokens, CancellationToken ct)
    {
        string text;
        var sw = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            using var resp = await _http.PostAsJsonAsync(new Uri("/api/chat", UriKind.Relative), body, ct).ConfigureAwait(false);
            text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                break;
            }
            if ((int)resp.StatusCode >= 500 && attempt == 1)
            {
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false); // transient server error: one retry
                continue;
            }
            throw ServerError(model, resp.StatusCode, text);
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new VisionException($"{model}: response is not JSON");
        }
        var root = doc.RootElement;
        var promptTokens = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("prompt_eval_count", out var pe) && pe.TryGetInt32(out var n) ? n : 0;
        Stats.Request(model, maxTokens <= YesNoTokens ? "yes/no" : "json", sw.Elapsed, Nanoseconds(root, "load_duration") ?? TimeSpan.Zero, promptTokens);
        // A request that fills the context leaves no room for the answer - Ollama would cut it or the answer. Such a
        // request is too long for every file alike (the prompts grow with the term and name lists), not a file's fault.
        if (promptTokens + maxTokens > ContextTokens)
        {
            doc.Dispose();
            throw new VisionException($"{model}: request of {promptTokens} tokens plus {maxTokens} for the answer exceeds the context of {ContextTokens}",
                VisionFailure.Context);
        }
        return doc;
    }

    /// <summary>Ollama's own error message ({"error": "..."}), shortened to 200 characters; null if there is none. Never contains image data.</summary>
    internal static string? OllamaMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
            {
                var msg = e.GetString()!.ReplaceLineEndings(" ");
                return msg.Length > 200 ? msg[..200] + "…" : msg;
            }
        }
        catch (JsonException)
        {
            // not JSON: no detail
        }
        return null;
    }

    /// <summary>Ollama's own error message as " – message" for the log ("" without one).</summary>
    internal static string ErrorText(string body) => OllamaMessage(body) is { } msg ? " – " + msg : "";

    public async Task UnloadAsync(string model, CancellationToken ct = default)
    {
        var body = new JsonObject { ["model"] = AppConfig.ValidateModel(model), ["keep_alive"] = 0 };
        using var resp = await _http.PostAsJsonAsync(new Uri("/api/generate", UriKind.Relative), body, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>A download stops when Ollama reports nothing for this long (no overall limit: gigabytes take a while).</summary>
    public static readonly TimeSpan PullStallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Downloads a model with the local Ollama (setup assistant: button "Herunterladen" after a
    /// question). Ollama fetches it from its registry; nothing of the user is sent. Cloud models are refused before any
    /// request. Throws <see cref="ModelPullException"/> on Ollama's error, a broken answer, an answer that ends without
    /// "success" or no progress for <paramref name="stallTimeout"/> (default <see cref="PullStallTimeout"/>).
    /// </summary>
    public async Task PullAsync(string model, IProgress<PullProgress>? progress = null, TimeSpan? stallTimeout = null, CancellationToken ct = default)
    {
        model = AppConfig.ValidateModel(model);
        var stall = stallTimeout ?? PullStallTimeout;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(stall);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/pull", UriKind.Relative))
            {
                Content = JsonContent.Create(new JsonObject { ["model"] = model, ["stream"] = true }),
            };
            // headers only: HttpClient.Timeout ends with them, the body is watched for progress instead
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, watch.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var detail = ErrorText(await resp.Content.ReadAsStringAsync(watch.Token).ConfigureAwait(false));
                throw new ModelPullException($"{model}: HTTP {(int)resp.StatusCode}{detail}");
            }
            using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(watch.Token).ConfigureAwait(false));
            while (await reader.ReadLineAsync(watch.Token).ConfigureAwait(false) is { } line)
            {
                watch.CancelAfter(stall); // progress: the clock starts again
                if (line.Length == 0)
                {
                    continue;
                }
                PullProgress step;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("error", out _))
                    {
                        throw new ModelPullException(model + ErrorText(line));
                    }
                    step = new PullProgress(r.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "",
                        r.TryGetProperty("completed", out var c) && c.TryGetInt64(out var cv) ? cv : 0,
                        r.TryGetProperty("total", out var t) && t.TryGetInt64(out var tv) ? tv : 0);
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException) // not JSON / not an object / wrong types
                {
                    throw new ModelPullException($"{model}: unexpected answer from Ollama");
                }
                progress?.Report(step);
                if (step.Status == "success")
                {
                    return;
                }
            }
            throw new ModelPullException($"{model}: download ended without success");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ModelPullException($"{model}: no progress for {stall.TotalMinutes:0.#} min");
        }
        // The streamed answer is read directly, so a connection that ends (Ollama stopped or updated in the
        // middle of a download) arrives as an IOException (HttpIOException), not as an HttpRequestException
        catch (IOException e)
        {
            throw new ModelPullException($"{model}: the connection to Ollama ended ({e.Message})");
        }
    }

    internal static TagSuggestion ParseAnswer(string model, string? content, string? doneReason)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new VisionException($"{model}: empty answer (done_reason={doneReason})");
        }
        if (doneReason == "length")
        {
            throw new VisionException($"{model}: answer cut off at {MaxOutputTokens} tokens");
        }
        try
        {
            using var doc = JsonDocument.Parse(content);
            var tags = doc.RootElement.GetProperty("tags").EnumerateArray().Select(t => t.GetString() ?? throw new FormatException()).ToList();
            if (tags.Count is < 1 or > 15)
            {
                throw new FormatException();
            }
            var desc = doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            return new TagSuggestion(tags, desc);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new VisionException($"{model}: answer is not valid JSON for the schema");
        }
    }
}

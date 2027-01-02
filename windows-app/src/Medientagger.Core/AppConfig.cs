using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// An invalid setting or settings file. Thrown with a <see cref="LocalText"/> when the reason is written for the window
/// (a term that exists already, ...): <see cref="Text"/> then has it in the UI language, the message (for the log) is
/// English. Without one the message is technical English and the window says only that something failed.
/// </summary>
public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message)
    {
    }

    public ConfigException(LocalText text) : base((text ?? throw new ArgumentNullException(nameof(text))).English) => Text = text;

    /// <summary>The reason for the window, or null (then only the log has it).</summary>
    public LocalText? Text { get; }
}

public sealed record OllamaSettings(string Host, string ProposeModel, string VerifyModel)
{
    public static OllamaSettings Default { get; } = new("http://127.0.0.1:11434", "qwen3-vl:8b-instruct", "gemma4:12b");

    /// <summary>
    /// The app prescribes the measured models;
    /// only in expert mode the models of config.json count (local ones only, <see cref="AppConfig.ValidateModel"/>).
    /// In config.json, so every PC sharing the settings analyses with the same models.
    /// </summary>
    public bool ExpertMode { get; init; }

    /// <summary>The models the app prescribes (the measured pair).</summary>
    public bool UsesStandardModels => ProposeModel == Default.ProposeModel && VerifyModel == Default.VerifyModel;

    /// <summary>Off: the prescribed models (the models of config.json are dropped); on: these two.</summary>
    public OllamaSettings WithModels(bool expertMode, string proposeModel, string verifyModel) => expertMode
        ? this with { ExpertMode = true, ProposeModel = AppConfig.ValidateModel(proposeModel), VerifyModel = AppConfig.ValidateModel(verifyModel) }
        : this with { ExpertMode = false, ProposeModel = Default.ProposeModel, VerifyModel = Default.VerifyModel };

    internal string ToJson() => ExpertMode
        ? $"{{ \"host\": {JsonFileEdit.Json(Host)}, \"expertMode\": true, \"proposeModel\": {JsonFileEdit.Json(ProposeModel)}, \"verifyModel\": {JsonFileEdit.Json(VerifyModel)} }}"
        : $"{{ \"host\": {JsonFileEdit.Json(Host)} }}";

    /// <summary>
    /// Writes the Ollama settings into config.json without touching anything else (comments, layout); the result is
    /// checked before it replaces the file.
    /// </summary>
    public static void Save(string configPath, OllamaSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, "{\n}\n");
        }
        JsonFileEdit.Apply(configPath, text => [JsonFileEdit.Replace(text, "ollama", settings.ToJson())],
            tmp => AppConfig.Load(tmp).Ollama == settings, AppConfig.NotSaved);
    }
}

/// <summary>
/// Trial run sample. Development (config.json → trial): memes from one folder, photos and a few
/// videos from others. Everyone else: automatically from the selected folders, see
/// <see cref="Automatic"/>.
/// </summary>
public sealed record TrialSettings(string? MemeFolder, IReadOnlyList<string> PhotoFolders, int Memes = 15, int Photos = 30, int Videos = 5)
{
    public static TrialSettings Default { get; } = new(null, []);

    /// <summary>Subfolders that are left out (the excluded folders of the selection).</summary>
    public IReadOnlyList<string> Excluded { get; init; } = [];

    /// <summary>Too few videos: the sample is filled up with images, so it keeps its size.</summary>
    public bool FillWithImages { get; init; }

    public bool IsConfigured => MemeFolder is not null || PhotoFolders.Count > 0;

    /// <summary>~50 files from the user's own selection: 45 images (photos, memes, screenshots etc.) and 5 videos.</summary>
    public static TrialSettings Automatic(IReadOnlyList<string> selected, IReadOnlyList<string> excluded) =>
        new(null, selected, Memes: 0, Photos: 45, Videos: 5) { Excluded = excluded, FillWithImages = true };
}

/// <summary>Project configuration (config.json, synced and versioned). Never contains secrets or local paths.</summary>
public sealed partial record AppConfig(Uri? ServerUrl, OllamaSettings Ollama, IReadOnlyList<string> SelectedFolders, IReadOnlyList<string> ExcludedFolders)
{
    /// <summary>For the log when config.json could not be written and checked (the window shows its own text).</summary>
    internal const string NotSaved = "The settings could not be saved safely";

    public TrialSettings Trial { get; init; } = TrialSettings.Default;

    /// <summary>Strictness and switched-off areas (solution assistant / setup).</summary>
    public AnalysisSettings Analysis { get; init; } = AnalysisSettings.Default;

    /// <summary>Formats that are tagged and the size limits (setup → file formats).</summary>
    public FileSettings Files { get; init; } = FileSettings.Default;

    /// <summary>The sample actually used: config.json → trial if set (development), otherwise from the selected folders.</summary>
    public TrialSettings Sample => Trial.IsConfigured ? Trial : TrialSettings.Automatic(SelectedFolders, ExcludedFolders);

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static AppConfig Default { get; } = new(null, OllamaSettings.Default, [], []);

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            return Default;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
        RejectSecrets(doc.RootElement, "");
        var root = doc.RootElement;

        Uri? server = null;
        if (root.TryGetProperty("server", out var s) && s.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
        {
            server = ValidateServerUrl(u.GetString()!);
        }

        var o = root.TryGetProperty("ollama", out var oe) ? oe : default;
        // The models of config.json count only in expert mode - otherwise the prescribed (measured) pair
        var expert = o.ValueKind == JsonValueKind.Object && o.TryGetProperty("expertMode", out var em)
            ? em.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new ConfigException("ollama.expertMode must be true or false"),
            }
            : false;
        var ollama = new OllamaSettings(
            ValidateOllamaHost(Str(o, "host") ?? OllamaSettings.Default.Host).ToString().TrimEnd('/'),
            expert ? ValidateModel(Str(o, "proposeModel") ?? OllamaSettings.Default.ProposeModel) : OllamaSettings.Default.ProposeModel,
            expert ? ValidateModel(Str(o, "verifyModel") ?? OllamaSettings.Default.VerifyModel) : OllamaSettings.Default.VerifyModel)
        {
            ExpertMode = expert,
        };

        var f = root.TryGetProperty("folders", out var fe) ? fe : default;
        var t = root.TryGetProperty("trial", out var te) ? te : default;
        var memeFolder = Str(t, "memeFolder");
        var trial = new TrialSettings(
            memeFolder is null ? null : ServerPath(memeFolder, "trial.memeFolder"),
            ServerPaths(t, "photoFolders", "trial"));
        var analysis = root.TryGetProperty("analysis", out var ae) ? AnalysisSettings.Parse(ae) : AnalysisSettings.Default;
        var files = root.TryGetProperty("files", out var fs) ? FileSettings.Parse(fs) : FileSettings.Default;
        return new AppConfig(server, ollama, ServerPaths(f, "selected"), ServerPaths(f, "excluded")) { Trial = trial, Analysis = analysis, Files = files };
    }

    private static string ServerPath(string p, string where) =>
        p.StartsWith('/') ? MediaScanner.NormalizeRemote(p) : throw new ConfigException($"{where} must be a server path starting with '/'");

    private static List<string> ServerPaths(JsonElement folders, string name, string section = "folders")
    {
        var list = new List<string>();
        if (folders.ValueKind != JsonValueKind.Object || !folders.TryGetProperty(name, out var arr))
        {
            return list;
        }
        if (arr.ValueKind != JsonValueKind.Array)
        {
            throw new ConfigException($"{section}.{name} must be a list of server paths");
        }
        foreach (var item in arr.EnumerateArray())
        {
            var p = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (p is null || !p.StartsWith('/'))
            {
                throw new ConfigException($"{section}.{name} must contain server paths starting with '/'");
            }
            list.Add(MediaScanner.NormalizeRemote(p)); // rejects '.', '..' and control characters
        }
        return list;
    }

    public static Uri ValidateServerUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new ConfigException("Server URL must use https://");
        }
        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ConfigException("Server URL must be https://host[/path] without credentials, query or fragment");
        }
        return new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
    }

    public static Uri ValidateOllamaHost(string host)
    {
        if (!Uri.TryCreate(host.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query))
        {
            throw new ConfigException("Ollama host must be http://<loopback>:<port>");
        }
        var loopback = uri.IsLoopback && (uri.Host == "localhost" || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)));
        if (!loopback)
        {
            throw new ConfigException("Ollama host must be a loopback address (127.0.0.1, ::1, localhost) - images stay local");
        }
        return uri;
    }

    public static string ValidateModel(string name)
    {
        if (!ModelName().IsMatch(name))
        {
            throw new ConfigException($"Invalid model name: '{name}'");
        }
        if (name.Contains("cloud", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConfigException($"Cloud models are not allowed (images must stay local): {name}");
        }
        return name;
    }

    private static void RejectSecrets(JsonElement e, string path)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (SecretKey().IsMatch(p.Name))
                    {
                        throw new ConfigException($"config.json must not contain secrets (key '{path}{p.Name}'). Use the setup window.");
                    }
                    RejectSecrets(p.Value, $"{path}{p.Name}.");
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                {
                    RejectSecrets(item, path);
                }
                break;
            default:
                break;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex("(pass(word)?|secret|token|api[_-]?key|credential)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKey();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._\-/]*(:[a-z0-9._\-]+)?$")]
    private static partial Regex ModelName();
}

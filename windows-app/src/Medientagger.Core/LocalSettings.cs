using System.Text.Json;
using System.Text.Json.Serialization;

namespace Medientagger.Core;

/// <summary>
/// Per-PC preferences of the window (not synced, unlike config.json): settings.json in the local data folder.
/// A missing or unreadable file gives the defaults; saving writes a temp file and replaces atomically.
/// </summary>
public sealed class LocalSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Closing the window keeps the app running in the notification area (default: on).</summary>
    [JsonPropertyName("closeToTray")]
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// An Ollama started by the Medientagger ends with it - on a regular exit and also on a crash (default: on). Off: it
    /// keeps running after the Medientagger ends (other programs can use it; it holds GPU memory until stopped).
    /// </summary>
    [JsonPropertyName("bindOllama")]
    public bool BindOllama { get; set; } = true;


    /// <summary>
    /// Ollama's digest of each installed model, as last read (model → digest). Models belong to this PC, hence here
    /// and not in config.json. The pages use it; a run reads the digests fresh before it starts. Never null ("null" in
    /// the file reads as empty).
    /// </summary>
    [JsonPropertyName("modelDigests")]
    public Dictionary<string, string> ModelDigests
    {
        get => _modelDigests;
        set => _modelDigests = value ?? new(StringComparer.Ordinal);
    }

    private Dictionary<string, string> _modelDigests = new(StringComparer.Ordinal);

    /// <summary>New photos (and an unfinished full run) without a click: "idle" (default), "time" or "manual".</summary>
    [JsonPropertyName("newPhotos")]
    public string NewPhotos { get; set; } = "idle";

    /// <summary>Time of day for "time" (HH:mm).</summary>
    [JsonPropertyName("newPhotosAt")]
    public string NewPhotosAt { get; set; } = "03:00";

    /// <summary>"idle": minutes without keyboard or mouse before a run starts.</summary>
    [JsonPropertyName("idleMinutes")]
    public int IdleMinutes { get; set; } = 10;

    /// <summary>The user started the full run by hand once - only then the background continues it.</summary>
    [JsonPropertyName("fullRunStarted")]
    public bool FullRunStarted { get; set; }

    /// <summary>The day the last timed run counted for (yyyy-MM-dd).</summary>
    [JsonPropertyName("lastTimedRun")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastTimedRun { get; set; }

    /// <summary>
    /// UI language: "auto" (default: like the Nextcloud account, before that like Windows), "en", "de" (Du) or
    /// "de-DE" (Sie). See <see cref="Texts.L10n"/>.
    /// </summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = Texts.L10n.Auto;

    /// <summary>The Nextcloud account's language as last reported by the server app (e.g. "de", "de_DE"); null = unknown.</summary>
    [JsonPropertyName("accountLanguage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AccountLanguage { get; set; }

    /// <summary>
    /// The setup assistant was finished or skipped: it no longer opens by itself at the start. It can always be
    /// started again from the setup page.
    /// </summary>
    [JsonPropertyName("setupDone")]
    public bool SetupDone { get; set; }

    /// <summary>
    /// The setup assistant was left for a restart (moving the local data from its step "AI &amp; hardware"): it opens
    /// again at this step (0 = the first) at the next start, once (<see cref="SetupState.TakeResumeStep"/>);
    /// null = none. The file moves with the local data, so the step arrives at the new place.
    /// </summary>
    [JsonPropertyName("wizardResumeStep")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WizardResumeStep { get; set; }

    /// <summary>Look for newer versions of the Medientagger and Ollama at most once a week (default on).</summary>
    [JsonPropertyName("updateCheck")]
    public bool UpdateCheck { get; set; } = true;

    /// <summary>
    /// The thanks with the donation button after the first finished full run (shown once) was closed or used - it never
    /// shows again; from then on the request once a year (<see cref="DonationAsk"/>).
    /// </summary>
    [JsonPropertyName("donationThanksDone")]
    public bool DonationThanksDone { get; set; }

    /// <summary>The overview's hint on the setting "names on every image type" was closed for good ("Don't show again").</summary>
    [JsonPropertyName("namesHintDone")]
    public bool NamesHintDone { get; set; }

    /// <summary>When the last request for support (the thanks or the yearly one) ended; the next comes a year later.</summary>
    [JsonPropertyName("donationAskedAt")]
    public DateTimeOffset? DonationAskedAt { get; set; }

    /// <summary>"Don't ask again": no request for support any more (the sidebar entry stays).</summary>
    [JsonPropertyName("donationAskOff")]
    public bool DonationAskOff { get; set; }

    /// <summary>The first full run by hand asked about the words missing from the term list (<see cref="TermPrompt"/>).</summary>
    [JsonPropertyName("termQuestionDone")]
    public bool TermQuestionDone { get; set; }

    /// <summary>When the overview's hint on words missing from the term list was last ended by one of its buttons.</summary>
    [JsonPropertyName("termHintAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TermHintAt { get; set; }

    /// <summary>The words that hint had then: it comes again only for enough words not among them. Never null.</summary>
    [JsonPropertyName("termHintWords")]
    public List<string> TermHintWords
    {
        get => _termHintWords;
        set => _termHintWords = value ?? [];
    }

    private List<string> _termHintWords = [];

    /// <summary>"Don't show again" on that hint: it never comes back.</summary>
    [JsonPropertyName("termHintOff")]
    public bool TermHintOff { get; set; }

    /// <summary>
    /// Other PCs of the Nextcloud account that uploaded AI data and that the user accepted for this PC ("analyse on this
    /// PC anyway"): <see cref="OtherPcs.Key"/> per PC. Per PC on purpose - each PC decides for itself. Never null
    /// ("null" in the file reads as empty).
    /// </summary>
    [JsonPropertyName("acceptedOtherPcs")]
    public List<string> AcceptedOtherPcs
    {
        get => _acceptedOtherPcs;
        set => _acceptedOtherPcs = value ?? [];
    }

    private List<string> _acceptedOtherPcs = [];

    /// <summary>
    /// The graphics card below the minimum requirement for which the user chose "Analyse anyway"
    /// (<see cref="HardwareCheck.CardKey"/>: name and size); another card asks again. Null: not asked yet.
    /// </summary>
    [JsonPropertyName("untestedCardAccepted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UntestedCardAccepted { get; set; }

    /// <summary>The last run found Ollama holding the models on the processor; kept until a load lies in graphics memory again.</summary>
    [JsonPropertyName("ollamaOnProcessor")]
    public bool OllamaOnProcessor { get; set; }

    /// <summary>
    /// Seconds per GB the models took to load in the last run that measured it, when that was slow
    /// (<see cref="SlowLoad"/> and more); null: fast, or not measured yet.
    /// </summary>
    [JsonPropertyName("slowLoadSecondsPerGb")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SlowLoadSecondsPerGb { get; set; }

    /// <summary>
    /// From this many seconds per GB loading counts as slow: from an internal SSD measured 0.5-0.8 s per GB, a hard disk or
    /// a network drive reads at a few hundred MB per second at most.
    /// </summary>
    public const double SlowLoad = 3.0;

    /// <summary>
    /// Takes in what a run measured: <paramref name="onProcessor"/> (null: not read) and the load speed
    /// <paramref name="secondsPerGb"/> (null: too few loads). True when something changed.
    /// </summary>
    public bool Remember(bool? onProcessor, double? secondsPerGb)
    {
        var changed = false;
        if (onProcessor is { } cpu && cpu != OllamaOnProcessor)
        {
            OllamaOnProcessor = cpu;
            changed = true;
        }
        if (secondsPerGb is { } s)
        {
            double? slow = s >= SlowLoad ? Math.Round(s, 1) : null;
            changed |= slow != SlowLoadSecondsPerGb;
            SlowLoadSecondsPerGb = slow;
        }
        return changed;
    }

    /// <summary>When the update check last asked (ISO 8601); null = never.</summary>
    [JsonPropertyName("lastUpdateCheck")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>
    /// The result of the last update check for each program (<see cref="StoredUpdateStatus.Read"/>), so the card shows it
    /// after a restart and an update found stays offered. Never null ("null" in the file reads as empty).
    /// </summary>
    [JsonPropertyName("lastUpdateStatus")]
    public List<StoredUpdateStatus> LastUpdateStatus
    {
        get => _lastUpdateStatus;
        set => _lastUpdateStatus = value ?? [];
    }

    private List<StoredUpdateStatus> _lastUpdateStatus = [];

    /// <summary>
    /// What the window shows: "simple" or "all" (<see cref="AppView"/>). Not in the file: "all" - an existing settings
    /// file without it comes from an update, which keeps everything in view. A new installation (no file yet) starts with
    /// "simple" (<see cref="Load"/>).
    /// </summary>
    [JsonPropertyName("view")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? View { get; set; }

    /// <summary>The view in effect: "simple" only when stored so, anything else shows everything.</summary>
    [JsonIgnore]
    public AppView ViewMode => View == SimpleView ? AppView.Simple : AppView.All;

    public const string SimpleView = "simple";
    public const string AllView = "all";

    public static string Key(AppView view) => view == AppView.Simple ? SimpleView : AllView;

    /// <summary>The page "Diagnostics" was last opened then; warnings and errors after it are new.</summary>
    [JsonPropertyName("diagnoseSeenAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? DiagnoseSeenAt { get; set; }

    /// <summary>Width of the file list on the "Files" page in px, as the user dragged it; null = the default.</summary>
    [JsonPropertyName("filesListWidth")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FilesListWidth { get; set; }

    public const int MinIdleMinutes = 1;
    public const int MaxIdleMinutes = 240;

    [JsonIgnore]
    public NewPhotosMode Mode => NewPhotos switch
    {
        "time" => NewPhotosMode.Time,
        "manual" => NewPhotosMode.Manual,
        _ => NewPhotosMode.Idle, // unknown value: the default
    };

    public static string Key(NewPhotosMode mode) => mode switch
    {
        NewPhotosMode.Time => "time",
        NewPhotosMode.Manual => "manual",
        _ => "idle",
    };

    [JsonIgnore]
    public TimeOnly At => TimeOnly.TryParseExact(NewPhotosAt, "HH:mm", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var t) ? t : new TimeOnly(3, 0);

    [JsonIgnore]
    public TimeSpan IdleNeeded => TimeSpan.FromMinutes(Math.Clamp(IdleMinutes, MinIdleMinutes, MaxIdleMinutes));

    [JsonIgnore]
    public DateOnly? LastTimedRunDate => DateOnly.TryParseExact(LastTimedRun, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    /// <summary>
    /// The stored settings. No file: a new installation - the defaults with the view "simple". A file that cannot be read
    /// gives the defaults without a view (= "all"): it was written before, so nothing disappears from view by itself.
    /// </summary>
    public static LocalSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<LocalSettings>(File.ReadAllText(path), Json) ?? new() : new() { View = SimpleView };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}

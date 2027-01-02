using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>One line of a check report: translated for the window, English for the log. Ok = null means informational.</summary>
/// <param name="Key">The resource key of the text (null for a raw line) - lets the page tell which test a line belongs to.</param>
public sealed record CheckStep(bool? Ok, LocalText Message, string? Key = null)
{
    public static CheckStep Of(bool? ok, string key, params object?[] args) => new(ok, LocalText.Of(key, args), key);

    /// <summary>A line that is the same in every language (model output, paths).</summary>
    public static CheckStep Raw(bool? ok, string text) => new(ok, LocalText.Raw(text));

    public string Text => Message.Ui;
}

/// <summary>Everything the checks need, resolved at runtime.</summary>
public sealed record AppContextInfo(AppLocations Locations, AppConfig Config, NextcloudAccount Account)
{
    public static AppContextInfo Load(AppLocations locations)
    {
        var cfg = AppConfig.Load(locations.ConfigFile);
        var account = SyncFolders.FindAccount(SyncFolders.Parse(MedientaggerPaths.NextcloudCfg), cfg.ServerUrl);
        AppConfig.ValidateServerUrl(account.Url.ToString());
        return new AppContextInfo(locations, cfg, account);
    }

    /// <summary>The vocabulary file of the tag language (vocabulary.json or vocabulary.en.json).</summary>
    public string VocabularyFile => Locations.VocabularyFileFor(Config.Analysis.TagLanguage);

    /// <summary>
    /// The vocabulary in effect: the file of the tag language without blocked terms and without the switched-off areas.
    /// A file of another language is refused (its prompts would not match its words).
    /// </summary>
    public Vocabulary LoadVocabulary()
    {
        var vocab = Vocabulary.Load(VocabularyFile);
        if (vocab.Language != Config.Analysis.TagLanguage)
        {
            throw new ConfigException($"{Path.GetFileName(VocabularyFile)}: \"language\" is \"{vocab.Language}\", the tag language is \"{Config.Analysis.TagLanguage}\"");
        }
        return vocab.WithDisabled(Config.Analysis.DisabledAreas);
    }

    /// <summary>The vocabulary file of the tag language as written (blocked terms and switched-off areas included) - the term list page.</summary>
    public Vocabulary LoadVocabularyFile() => Vocabulary.LoadFile(VocabularyFile);

    /// <summary>
    /// The vocabulary in effect as it would be after adding <paramref name="term"/> to <paramref name="place"/> (nothing is
    /// written) - to count the files it would analyse again before asking.
    /// </summary>
    public Vocabulary VocabularyWithAdded(string term, TermPlace place) => VocabularyWithAdded([(term, place)]);

    /// <summary>The vocabulary in effect as it would be after adding all of <paramref name="items"/> (nothing is written).</summary>
    public Vocabulary VocabularyWithAdded(IReadOnlyList<(string Term, TermPlace Place)> items) =>
        Core.VocabularyFile.WithAdded(VocabularyFile, items).WithDisabled(Config.Analysis.DisabledAreas);

    /// <summary>The vocabulary in effect as it would be after moving <paramref name="term"/> to <paramref name="to"/> (nothing is written).</summary>
    public Vocabulary VocabularyWithMoved(string term, TermPlace to) =>
        Core.VocabularyFile.WithMoved(VocabularyFile, term, to).WithDisabled(Config.Analysis.DisabledAreas);

    /// <summary>
    /// Ollama's digests of the installed models as last read on this PC (settings.json, "modelDigests"; a run reads
    /// them fresh before it starts). Empty until Ollama answered once: the pages then assume the measured pair.
    /// </summary>
    public IReadOnlyDictionary<string, string> ModelDigests { get; init; } = new Dictionary<string, string>();

    /// <summary>The configured models with the digests in <see cref="ModelDigests"/>.</summary>
    public ModelIdentity Models => ModelIdentity.From(Config.Ollama, ModelDigests);

    /// <summary>
    /// The pipeline with the configured strictness, models and name rule (its version decides which files are analysed
    /// again).
    /// </summary>
    public TagPipeline CreatePipeline(Vocabulary vocabulary) => new(vocabulary, Config.Analysis.Strictness, Models, Config.Analysis.NamesOnAllTypes);

    public TagPipeline CreatePipeline() => CreatePipeline(LoadVocabulary());

    /// <summary>
    /// The description step of this configuration: tag language and models as <see cref="CreatePipeline(Vocabulary)"/>;
    /// null when the descriptions are switched off (<see cref="AnalysisSettings.Descriptions"/>).
    /// </summary>
    public DescriptionStep? CreateDescription(Vocabulary vocabulary) =>
        Config.Analysis.Descriptions == ContentSwitch.On ? new(vocabulary, Models) : null;

    /// <summary>
    /// The version of the description step, without reading the vocabulary (its language is the tag language); null when
    /// the descriptions are switched off - then no page shows, reviews or uploads a sentence.
    /// </summary>
    public SentenceVersion? DescriptionVersion =>
        Config.Analysis.Descriptions == ContentSwitch.On
            ? DescriptionStep.VersionFor(Config.Analysis.TagLanguage, Models, Config.Analysis.DisabledAreas) : null;

    /// <summary>The texts read in the images go to Nextcloud (<see cref="AnalysisSettings.ImageTexts"/> on).</summary>
    public bool SendsImageTexts => Config.Analysis.ImageTexts == ContentSwitch.On;

    /// <summary>
    /// The upload of the review view with the switches of this configuration: sentences only with the descriptions on,
    /// texts only with the image texts on.
    /// </summary>
    public TagUploader CreateUploader(Catalog catalog, ITagServer server, ErrorLimit limit) =>
        new(catalog, server, limit, DescriptionVersion, SendsImageTexts);

    /// <summary>
    /// The continuous upload of a run with the switches of this configuration; <paramref name="descriptionVersion"/> is the
    /// version of the run's description step (null: the descriptions are off).
    /// </summary>
    public RunUploader CreateRunUploader(string databasePath, ITagServer server, AppLog log, ErrorLimit limit, SentenceVersion? descriptionVersion) =>
        new(databasePath, server, log, limit, descriptionVersion, SendsImageTexts);

    /// <summary>The version <see cref="CreatePipeline()"/> would have, without reading the vocabulary (its language is the tag language).</summary>
    public string PipelineVersion => PipelineVersionWith(Config.Analysis);

    /// <summary>
    /// The pipeline version with other analysis settings or models (null: the configured ones) - every setting that is
    /// part of the version, for the question how many files a change would analyse again.
    /// </summary>
    public string PipelineVersionWith(AnalysisSettings analysis, ModelIdentity? models = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        return TagPipeline.VersionFor(analysis.TagLanguage, analysis.Strictness, models ?? Models, analysis.NamesOnAllTypes);
    }

    /// <summary>Reads the selected folders into the catalog (new, changed and vanished files; never our own folders).</summary>
    public ScanSummary ScanSelection(Catalog catalog, DateTimeOffset now)
    {
        var scan = MediaScanner.Scan(Account, Config.SelectedFolders, [.. Locations.OwnFolders], Config.ExcludedFolders, files: Config.Files);
        return catalog.ApplyScan(scan, Config.SelectedFolders, now, Config.ExcludedFolders, Config.Files);
    }
}

public static class Checks
{
    private const string TestTag = "Medientagger-connection-test";
    private const long InaccessibleFileId = 9_007_199_254_740_000;

    /// <summary>Server API (incl. ownership rules) and optionally Ollama. Returns true if all checks passed.</summary>
    public static async Task<bool> RunConnectionCheckAsync(AppContextInfo ctx, TokenVault vault, IProgress<CheckStep> report,
        bool withOllama, string? sampleImage, Func<Uri, string, ServerClient>? clientFactory = null, CancellationToken ct = default)
    {
        clientFactory ??= (u, t) => new ServerClient(u, t);
        var failures = 0;
        void Step(bool ok, string key, params object?[] args)
        {
            report.Report(CheckStep.Of(ok, key, args));
            if (!ok)
            {
                failures++;
            }
        }

        Step(true, nameof(Strings.Check_Account), ctx.Account.User, ctx.Account.Url, ctx.Account.Folders.Count);
        var token = vault.Load(ctx.Account.Url);
        if (token is null)
        {
            Step(false, nameof(Strings.Check_NoToken));
            return false;
        }

        using var client = clientFactory(ctx.Account.Url, token);
        var (user, appVersion) = await client.WhoAmIAsync(ct).ConfigureAwait(false);
        Step(user == ctx.Account.User, nameof(Strings.Check_TokenValid), user, appVersion);
        // No probe with a deliberately wrong token: every rejected token counts as a failed login in Nextcloud's
        // brute-force protection - repeated checks would get the user's IP throttled. The server
        // app's PHP tests prove that wrong tokens are rejected.

        // a synced file to resolve: the first file of a sync folder
        var probe = FirstSyncedFile(ctx);
        var folder = probe is null ? null : ctx.Account.FolderFor(probe);
        if (probe is null || folder is null)
        {
            Step(false, nameof(Strings.Check_NoSyncedFile));
            return false;
        }
        var remote = folder.ToRemote(probe);
        var info = await client.ResolveAsync([remote, remote + ".does-not-exist", "/../x"], ct).ConfigureAwait(false);
        var rf = info.GetValueOrDefault(remote);
        Step(rf is not null, nameof(Strings.Check_PathResolved), remote, rf?.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-");
        Step(info.GetValueOrDefault(remote + ".does-not-exist") is null && info.GetValueOrDefault("/../x") is null,
            nameof(Strings.Check_BadPathsEmpty));
        if (rf is null)
        {
            return false;
        }

        async Task<Dictionary<string, string>> Tags() =>
            (await client.QueryAsync([rf.Id], ct).ConfigureAwait(false)).GetValueOrDefault(rf.Id, [])
                .ToDictionary(t => t.Tag, t => t.Source, StringComparer.Ordinal);

        // the test tag sits on a real file of the user: whatever happens after setting it, it is removed again
        var removed = false;
        try
        {
            await client.ApplyAsync([new TagChange(rf.Id, [TestTag], [])], TagSource.Manual, ct).ConfigureAwait(false);
            Step((await Tags().ConfigureAwait(false)).GetValueOrDefault(TestTag) == "manual", nameof(Strings.Check_ManualTagSet), TestTag);
            await client.ApplyAsync([new TagChange(rf.Id, [], [TestTag])], TagSource.Ai, ct).ConfigureAwait(false);
            Step((await Tags().ConfigureAwait(false)).ContainsKey(TestTag), nameof(Strings.Check_AiCannotRemove));
            await client.ApplyAsync([new TagChange(rf.Id, [], [TestTag])], TagSource.Manual, ct).ConfigureAwait(false);
            removed = !(await Tags().ConfigureAwait(false)).ContainsKey(TestTag);
            Step(removed, nameof(Strings.Check_ManualRemove));
        }
        finally
        {
            if (!removed)
            {
                try
                {
                    await client.ApplyAsync([new TagChange(rf.Id, [], [TestTag])], TagSource.Manual, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e) when (e is ServerApiException or HttpRequestException or TaskCanceledException)
                {
                    // never hide the error that broke off the check; the user learns where the tag is left
                    report.Report(CheckStep.Of(false, nameof(Strings.Check_TestTagLeft), TestTag, remote));
                }
            }
        }
        var res = await client.ApplyAsync([new TagChange(InaccessibleFileId, [TestTag], [])], TagSource.Ai, ct).ConfigureAwait(false);
        Step(res[0].TryGetProperty("error", out var err) && err.GetString() == "not_accessible", nameof(Strings.Check_Inaccessible));

        if (withOllama)
        {
            failures += await RunOllamaCheckAsync(ctx, report, sampleImage, ct).ConfigureAwait(false);
        }
        // no summary line: the caller shows the outcome (the diagnostics page puts it in a box above the lines)
        return failures == 0;
    }

    private static async Task<int> RunOllamaCheckAsync(AppContextInfo ctx, IProgress<CheckStep> report, string? sampleImage, CancellationToken ct)
    {
        var failures = 0;
        var models = new[] { ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel };
        using var ollama = new OllamaClient(ctx.Config.Ollama.Host);
        var installed = await ollama.ListModelsAsync(ct).ConfigureAwait(false);
        foreach (var m in models)
        {
            var ok = installed.Contains(m);
            report.Report(CheckStep.Of(ok, nameof(Strings.Check_ModelPresent), m));
            failures += ok ? 0 : 1;
        }
        var img = sampleImage ?? FindSampleImage(ctx);
        if (img is null)
        {
            report.Report(CheckStep.Of(false, nameof(Strings.Check_NoTestImage)));
            return failures + 1;
        }
        report.Report(CheckStep.Of(null, nameof(Strings.Check_TestImage), img));
        var jpeg = ImagePreparer.PrepareJpeg(img);
        try
        {
            foreach (var m in models)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var s = await ollama.SuggestTagsAsync(m, jpeg, ctx.Config.Analysis.TagLanguage, OllamaClient.KeepAliveRun, ct).ConfigureAwait(false);
                    report.Report(CheckStep.Raw(true, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{m} ({sw.Elapsed.TotalSeconds:F1} s): {string.Join(", ", s.Tags)}")));
                    if (s.Description is not null)
                    {
                        report.Report(CheckStep.Raw(null, "    " + s.Description));
                    }
                }
                catch (VisionException e)
                {
                    report.Report(CheckStep.Raw(false, e.Message));
                    failures++;
                }
            }
            report.Report(CheckStep.Of(null, nameof(Strings.Check_JudgeYourself)));
            if (await OnProcessorAsync(ollama, models, ct).ConfigureAwait(false) is { } cpu)
            {
                report.Report(CheckStep.Of(!cpu, cpu ? nameof(Strings.Check_OnProcessor) : nameof(Strings.Check_OnGraphicsCard)));
                failures += cpu ? 1 : 0;
            }
        }
        finally
        {
            // One-off check: free GPU memory right away.
            foreach (var m in models)
            {
                try
                {
                    await ollama.UnloadAsync(m, CancellationToken.None).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    report.Report(CheckStep.Of(false, nameof(Strings.Check_CouldNotUnload), m));
                }
            }
        }
        return failures;
    }

    /// <summary>
    /// Whether Ollama holds <paramref name="models"/> on the processor: true when each one listed lies with 0 bytes in
    /// graphics memory, false when one lies there, null when none is listed or the list cannot be read in time.
    /// </summary>
    internal static async Task<bool?> OnProcessorAsync(OllamaClient ollama, IReadOnlyList<string> models, CancellationToken ct)
    {
        try
        {
            var sizes = await ollama.GraphicsMemoryAsync(ct).ConfigureAwait(false);
            var listed = sizes.Where(p => models.Any(m => Situation.FullModelName(m) == Situation.FullModelName(p.Key))).Select(p => p.Value).ToList();
            return listed.Count == 0 ? null : listed.All(v => v == 0);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>The first file (any type) directly in a sync folder or its first subfolders - only its path is sent (resolve).</summary>
    public static string? FirstSyncedFile(AppContextInfo ctx)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint };
        return ctx.Account.Folders.Where(f => Directory.Exists(f.Local))
            .SelectMany(f => Directory.EnumerateFiles(f.Local, "*", opts)
                .Where(p => !Path.GetFileName(p).StartsWith('.') && !ctx.Locations.OwnFolders.Any(own => AppLocations.IsInside(p, own))).Take(1))
            .FirstOrDefault();
    }

    /// <summary>First real photo in the sync folders (skips the project, app caches and tiny files).</summary>
    public static string? FindSampleImage(AppContextInfo ctx, int maxFiles = 20_000)
    {
        var seen = 0;
        string[] skip = ["cache", "webcache", "webcache2", "appdata", ".git"];
        foreach (var f in ctx.Account.Folders.Where(f => Directory.Exists(f.Local)))
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
            foreach (var p in Directory.EnumerateFiles(f.Local, "*.jp*g", opts))
            {
                if (++seen > maxFiles)
                {
                    return null;
                }
                if (ctx.Locations.OwnFolders.Any(own => AppLocations.IsInside(p, own))
                    || p.Split(Path.DirectorySeparatorChar).Any(part => skip.Contains(part, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (new FileInfo(p).Length > 300_000)
                {
                    return p;
                }
            }
        }
        return null;
    }
}

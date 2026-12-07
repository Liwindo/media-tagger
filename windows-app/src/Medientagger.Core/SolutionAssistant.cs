namespace Medientagger.Core;

/// <summary>What blocking did: how many terms, and the fresh sample drawn to measure honestly.</summary>
public sealed record BlockResult(IReadOnlyList<string> Blocked, int Round, int SampleFiles);

/// <summary>
/// The solution assistant. Offered when the
/// current trial round is fully reviewed and its error rate is not below the user's limit (<see cref="ErrorLimit"/>):
/// <list type="number">
/// <item>Block the terms the user marked wrong (one click) - and draw a fresh sample: measured on the round they were
///       found in, the rate would flatter (those exact errors are gone, equally bad terms that happened not to occur
///       remain).</item>
/// <item>Stricter checking (<see cref="Strictness"/>) - a subset of the tags; the sample is analysed again, the marks stay.</item>
/// <item>Switch areas off (<see cref="AnalysisArea"/>) - their tags are dropped at once.</item>
/// <item>Raise the limit: after a clear warning with the measured rate; applies to later
///       samples too (<see cref="ErrorLimitChange"/>).</item>
/// </list>
/// </summary>
public static class SolutionAssistant
{
    /// <summary>The assistant is shown: the round is fully reviewed, did not pass and was not started anyway.</summary>
    public static bool IsNeeded(ReleaseState state) => state.Stats.Complete && !state.Released;

    /// <summary>Terms marked wrong that can be blocked (in the vocabulary in effect), most wrong first.</summary>
    public static IReadOnlyList<TagErrors> BlockCandidates(ReviewStats stats, Vocabulary vocab)
    {
        var terms = vocab.AllTerms.ToHashSet(StringComparer.Ordinal);
        return [.. stats.WrongTerms.Where(t => terms.Contains(t.Tag))];
    }

    /// <summary>Wrong tags per area (step 3: which area caused how many of the errors).</summary>
    public static IReadOnlyDictionary<AnalysisArea, int> WrongByArea(ReviewStats stats, Vocabulary vocab) =>
        stats.WrongTerms.Select(t => (Area: vocab.AreaOf(t.Tag), t.Wrong)).Where(x => x.Area is not null)
            .GroupBy(x => x.Area!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.Wrong));

    /// <summary>
    /// Step 1: blocks the terms in vocabulary.json, drops their tags at once (<see cref="VocabularyChanges"/>) and draws a
    /// fresh trial round. <paramref name="pipeline"/> creates the pipeline in effect after the change (strictness, areas).
    /// A round without files (nothing left to sample) is not added; the current round then stays.
    /// </summary>
    /// <param name="usable">which files the new round may hold (<see cref="FileFilter"/>); null = the shipped formats and
    /// limits without RAW</param>
    public static BlockResult BlockAndResample(Catalog catalog, string vocabularyFile, Func<TagPipeline> pipeline, TrialSettings sample,
        IReadOnlyCollection<string> terms, DateTimeOffset now, AppLog? log = null, Func<CatalogFile, bool>? usable = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        usable ??= FileFilter.For(catalog.Files(), FileSettings.Default, rawReleased: false).Allows;
        var before = Vocabulary.LoadFile(vocabularyFile).BlockedTerms.ToHashSet(StringComparer.Ordinal);
        VocabularyFile.Block(vocabularyFile, terms);
        var blocked = Vocabulary.LoadFile(vocabularyFile).BlockedTerms.Where(t => !before.Contains(t)).ToList();
        var pipe = pipeline();
        VocabularyChanges.Apply(catalog, pipe.Vocabulary, pipe.Version, now, log);
        var files = catalog.DrawNewTrial(sample, usable, now);
        var round = catalog.TrialRound();
        log?.Info("Assistant", $"Blocked: {(blocked.Count == 0 ? "-" : string.Join(", ", blocked))}; " +
            (files.Count > 0 ? $"new sample {round} with {files.Count} files" : "no undrawn files left - the sample stays"));
        return new BlockResult(blocked, round, files.Count);
    }

    /// <summary>Step 4: the smallest limit (in steps of 0.5 %) the measured sample would pass; null if not even 20 % would.</summary>
    public static ErrorLimit? RaiseSuggestion(ReviewStats stats) => ErrorLimit.SmallestPassing(stats.Wrong, stats.Tags);
}

/// <summary>
/// What changing the acceptable error rate does to the current sample - the question before saving names it: a
/// higher limit can release a sample that was locked (the full run may start, its tags go up), a lower one can lock a
/// released sample (the full run and its uploads stop until the sample meets the limit again). Nothing is analysed again.
/// </summary>
public sealed record ErrorLimitChange(ErrorLimit From, ErrorLimit To, ReleaseState Before, ReleaseState After)
{
    /// <summary>The new limit releases the fully reviewed sample.</summary>
    public bool Releases => !Before.Released && After.Released;

    /// <summary>The new limit locks the released sample.</summary>
    public bool Locks => Before.Released && !After.Released;

    public static ErrorLimitChange Preview(Catalog catalog, ErrorLimit from, ErrorLimit to) =>
        new(from, to, ReleaseState.Of(catalog, from), ReleaseState.Of(catalog, to));

    /// <summary>Writes the limit into config.json (comments and the other settings stay) and logs it in English.</summary>
    public void Save(string configFile, AnalysisSettings current, AppLog? log = null)
    {
        AnalysisSettings.Save(configFile, current with { ErrorLimit = To });
        var line = $"Acceptable error rate {To.Text(english: true)} (was {From.Text(english: true)})";
        if (After.Stats.ErrorRate is { } rate && (Releases || Locks))
        {
            var sample = $"the reviewed sample ({ReviewStats.FormatRate(rate, precise: true, To, english: true)}, " +
                         $"{After.Stats.Wrong} of {After.Stats.Tags} tags wrong)";
            if (Releases)
            {
                log?.Warn("Settings", $"{line}: {sample} is released by the user");
                return;
            }
            line += $": {sample} is locked now";
        }
        log?.Info("Settings", line);
    }
}

using System.Text;

namespace Medientagger.Core;

/// <summary>One analysed file in the review view.</summary>
public sealed record ReviewItem(CatalogFile File, FileResult Result, IReadOnlySet<string> Wrong, bool Reviewed)
{
    /// <summary>Tags the user says are missing (not part of the error rate; used for tuning).</summary>
    public IReadOnlySet<string> Missing { get; init; } = new HashSet<string>();

    /// <summary>
    /// Tags of the AI the user deleted in Nextcloud (never uploaded again for this file). Filled only for the option
    /// "all analysed files" (<see cref="ReviewScope.Items"/>).
    /// </summary>
    public IReadOnlySet<string> Gone { get; init; } = new HashSet<string>();

    /// <summary>Accepted tags the user saw at the last review (empty if never reviewed).</summary>
    public IReadOnlySet<string> Seen { get; init; } = new HashSet<string>();

    /// <summary>Accepted tags the user has not seen yet (all of them if the file was never reviewed).</summary>
    public IEnumerable<string> NewTags => Result.Tags.Where(t => !Seen.Contains(t));

    /// <summary>Accepted tags the user marked wrong (marks for tags that are no longer accepted do not count).</summary>
    public IEnumerable<string> WrongAccepted => Result.Tags.Where(Wrong.Contains);

    /// <summary>Only files with at least one tag can be wrong; files without tags are optional (missing tags only).</summary>
    public bool NeedsReview => Result.Tags.Count > 0;

    /// <summary>
    /// Not looked at since its latest analysis, but that analysis came after the recorded
    /// release of its round with the same pipeline (a targeted re-analysis after a vocabulary change, e.g. newly approved
    /// names). The release keeps the file: it counts with the tags the user saw (<see cref="Seen"/>), its
    /// <see cref="NewTags"/> wait in the review view.
    /// </summary>
    public bool Held { get; init; }

    /// <summary>The tags that count for the error rate: all of a looked-at file, only the seen ones of a held file.</summary>
    public IEnumerable<string> CountedTags => Reviewed ? Result.Tags : Result.Tags.Where(Seen.Contains);
}

public sealed record TagErrors(string Tag, int Wrong, int Total);

public sealed record TagCount(string Tag, int Count);

/// <summary>
/// The measured precision of the reviewed files: wrong tags / assigned tags, counted only for files the user has looked
/// at (after their latest analysis). Upload stays locked until every file with tags was reviewed and the rate is below
/// the user's <see cref="ErrorLimit"/> (2 % unless the user chose another). Missing tags are
/// reported separately. A file re-analysed after the recorded release of its round with the same pipeline counts
/// as reviewed with the tags the user saw (<see cref="ReviewItem.Held"/>).
/// </summary>
public sealed record ReviewStats(int ToReview, int Reviewed, int WithoutTags, int Tags, int Wrong, IReadOnlyList<TagErrors> WrongTerms, ErrorLimit Limit)
{
    public IReadOnlyList<TagCount> MissingTerms { get; init; } = [];

    /// <summary>Files counted with the tags the user saw, whose new tags wait for a look (included in <see cref="Reviewed"/>).</summary>
    public int Held { get; init; }

    public int Missing => MissingTerms.Sum(t => t.Count);

    public double? ErrorRate => Tags == 0 ? null : (double)Wrong / Tags;

    public bool Complete => ToReview > 0 && Reviewed == ToReview;

    public bool Passed => Complete && ErrorRate is { } rate && Limit.Passes(rate);

    /// <summary>
    /// The error rate as shown: <paramref name="precise"/> (developer mode) two decimals; otherwise one decimal, rounded
    /// away from the <paramref name="limit"/> (below: down, from the limit on: up) - with 2 % a passing 1.97 % never reads
    /// as "2.0 %" and a failing 2.04 % never as "2.0 %" that looks like a pass. Numbers in Windows' regional format, the
    /// percent sign as the UI language writes it; <paramref name="english"/>: for the log.
    /// </summary>
    public static string FormatRate(double rate, bool precise, ErrorLimit limit, bool english = false)
    {
        var culture = english ? System.Globalization.CultureInfo.InvariantCulture : System.Globalization.CultureInfo.CurrentCulture;
        var pattern = english ? Texts.L10n.InEnglish(nameof(Texts.Strings.Common_Percent)) : Texts.Strings.Common_Percent;
        string number;
        if (precise)
        {
            number = Math.Round(rate * 100, 2, MidpointRounding.AwayFromZero).ToString("0.00", culture);
        }
        else
        {
            var tenths = rate * 1000;
            var shown = (limit.Passes(rate) ? Math.Floor(tenths + 1e-9) : Math.Ceiling(tenths - 1e-9)) / 10;
            number = shown.ToString("0.0", culture);
        }
        return string.Format(culture, pattern, number);
    }

    public static ReviewStats From(IReadOnlyList<ReviewItem> items, ErrorLimit limit)
    {
        var reviewed = items.Where(i => i.NeedsReview && (i.Reviewed || i.Held)).ToList();
        var terms = reviewed
            .SelectMany(i => i.CountedTags.Select(t => (Tag: t, Wrong: i.Wrong.Contains(t))))
            .GroupBy(x => x.Tag, StringComparer.Ordinal)
            .Select(g => new TagErrors(g.Key, g.Count(x => x.Wrong), g.Count()))
            .Where(t => t.Wrong > 0)
            .OrderByDescending(t => t.Wrong).ThenBy(t => t.Tag, StringComparer.Ordinal)
            .ToList();
        var missing = items
            .SelectMany(i => i.Missing)
            .GroupBy(t => t, StringComparer.Ordinal)
            .Select(g => new TagCount(g.Key, g.Count()))
            .OrderByDescending(t => t.Count).ThenBy(t => t.Tag, StringComparer.Ordinal)
            .ToList();
        return new ReviewStats(
            items.Count(i => i.NeedsReview),
            reviewed.Count,
            items.Count(i => !i.NeedsReview),
            reviewed.Sum(i => i.CountedTags.Count()),
            reviewed.Sum(i => i.CountedTags.Count(i.Wrong.Contains)),
            terms,
            limit)
        {
            MissingTerms = missing,
            Held = reviewed.Count(i => !i.Reviewed),
        };
    }
}

/// <summary>
/// The user released a trial round despite its error rate ("Trotzdem starten" in the solution assistant of older
/// versions), with the numbers measured then. Now the assistant raises the limit instead; such releases stay valid.
/// </summary>
public sealed record GateOverride(int Round, double ErrorRate, int Tags, int Wrong, DateTimeOffset At);

/// <summary>
/// Whether the full run and the uploads are released: the current trial round passed (fully reviewed, below the user's
/// error limit), or the user started it anyway in an older version - valid while the round stays fully reviewed and its error rate
/// is not worse than the one the user accepted.
/// </summary>
public sealed record ReleaseState(ReviewStats Stats, GateOverride? Override)
{
    public bool OverrideValid => !Stats.Passed && Override is not null && Stats.Complete && Stats.ErrorRate is { } r && r <= Override.ErrorRate + 1e-9;

    public bool Released => Stats.Passed || OverrideValid;

    /// <summary>
    /// The current trial round, judged against <paramref name="limit"/> (config.json → analysis.maxErrorPercent). A RAW
    /// review round never counts here (<see cref="RawReleaseState"/>): a RAW round that fails must not stop the other files,
    /// also not after RAW is switched off again.
    /// </summary>
    public static ReleaseState Of(Catalog catalog, ErrorLimit limit)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var round = catalog.MainTrialRound();
        return new ReleaseState(ReviewStats.From(catalog.ReviewItems(round > 0 ? catalog.TrialFiles(round) : []), limit),
            round > 0 ? catalog.GateOverrideOf(round) : null);
    }
}

/// <summary>
/// Whether RAW files join the full run and the uploads: the latest RAW review round is fully
/// reviewed and below the user's error limit. No round yet (<see cref="Stats"/> null) = not released. There is no
/// "start anyway" for RAW: the user switches RAW off or reviews another RAW round.
/// </summary>
public sealed record RawReleaseState(int Round, ReviewStats? Stats)
{
    public bool Released => Stats?.Passed == true;

    public static RawReleaseState Of(Catalog catalog, ErrorLimit limit)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var round = catalog.RawTrialRound();
        return new RawReleaseState(round, round == 0 ? null : ReviewStats.From(catalog.ReviewItems(catalog.TrialFiles(round)), limit));
    }
}

/// <summary>
/// The measured error rate of the descriptions, apart from the tags: the sentences of the current trial round made with
/// the current version of the step (not outdated, not empty). A judgement counts while the file's sentence is the one the
/// user saw; another sentence later makes it void. Released when every such sentence is judged and wrong / judged is
/// within the user's <see cref="ErrorLimit"/> - a wrong sentence never holds tags back and a wrong tag no sentence.
/// A judged sentence made again after the recorded release of its round with the same version keeps counting with the
/// judgement of the sentence the user saw (<see cref="Held"/>), like a held file of the tags.
/// </summary>
public sealed record DescriptionReviewStats(int ToReview, int Reviewed, int Wrong, ErrorLimit Limit)
{
    /// <summary>Sentences counted with the judgement of an earlier sentence (included in <see cref="Reviewed"/>).</summary>
    public int Held { get; init; }

    public double? ErrorRate => Reviewed == 0 ? null : (double)Wrong / Reviewed;

    public bool Complete => ToReview > 0 && Reviewed == ToReview;

    public bool Passed => Complete && ErrorRate is { } rate && Limit.Passes(rate);

    public static DescriptionReviewStats Of(Catalog catalog, ErrorLimit limit, SentenceVersion? version)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (version is null)
        {
            return new DescriptionReviewStats(0, 0, 0, limit); // descriptions switched off: no sentence to review
        }
        var round = catalog.MainTrialRound();
        var files = round > 0 ? catalog.TrialFiles(round).Select(f => f.Id).ToList() : [];
        var sentences = catalog.CurrentDescriptions(files, version).Where(d => d.Value.Length > 0).ToDictionary(d => d.Key, d => d.Value);
        var reviews = catalog.DescriptionReviews(sentences.Keys);
        var after = catalog.DescribedAfterRelease(round, sentences.Keys);
        var held = reviews.Where(r => sentences[r.Key] != r.Value.Text && after.Contains(r.Key)).Select(r => r.Key).ToHashSet();
        var judged = reviews.Where(r => sentences[r.Key] == r.Value.Text || held.Contains(r.Key)).ToList();
        return new DescriptionReviewStats(sentences.Count, judged.Count, judged.Count(r => r.Value.Wrong), limit) { Held = held.Count };
    }
}

/// <summary>Why the pipeline did not assign a tag the user says is missing - the input for tuning.</summary>
public enum MissingCause
{
    /// <summary>The word is not in vocabulary.json - the models could never output it.</summary>
    NotInVocabulary,

    /// <summary>In the vocabulary, but stage 1 (qwen) did not propose it.</summary>
    NotProposed,

    /// <summary>Proposed, but stage 2 (or a gating rule) rejected it - see the candidate's probabilities and reason.</summary>
    Rejected,

    /// <summary>Entered as missing earlier, but the current analysis assigns it (the entry is outdated).</summary>
    Found,
}

public sealed record MissingDiagnosis(string Tag, MissingCause Cause, Candidate? Candidate);

public static class ReviewInput
{
    /// <summary>
    /// Turns what the user typed into a tag: trimmed, single spaces, NFC; a vocabulary word in any letter case becomes
    /// the vocabulary spelling. Returns null if the result is not a valid tag (same rules as the server).
    /// </summary>
    public static string? NormalizeMissing(string? input, IEnumerable<string> vocabularyTerms) =>
        NormalizeMissing(input, w => vocabularyTerms.FirstOrDefault(t => string.Equals(t, w, StringComparison.OrdinalIgnoreCase)));

    /// <summary>As above, with the vocabulary's aliases ("Mensch" becomes "Person").</summary>
    public static string? NormalizeMissing(string? input, Vocabulary vocabulary) => NormalizeMissing(input, vocabulary.Resolve);

    private static string? NormalizeMissing(string? input, Func<string, string?> resolve)
    {
        if (input is null)
        {
            return null;
        }
        var tag = string.Join(' ', input.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (!Vocabulary.IsValidTag(tag))
        {
            return null;
        }
        return resolve(tag) ?? tag;
    }

    /// <summary>All words a tag can be in the vocabulary (the photo type is never a tag), sorted for the input list.</summary>
    public static IReadOnlyList<string> Terms(Vocabulary v) => [.. v.AllTerms.Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCulture)];

    /// <summary>Diagnosis with the vocabulary: a missing word that is an alias ("Mensch") is judged as its term ("Person").</summary>
    public static MissingDiagnosis Diagnose(string tag, IReadOnlyList<Candidate> candidates, Vocabulary vocabulary)
    {
        var term = vocabulary.Resolve(tag) ?? tag;
        var d = Diagnose(term, candidates, vocabulary.AllTerms.ToHashSet(StringComparer.Ordinal));
        return d with { Tag = tag };
    }

    public static MissingDiagnosis Diagnose(string tag, IReadOnlyList<Candidate> candidates, IReadOnlyCollection<string> vocabularyTerms)
    {
        if (candidates.FirstOrDefault(c => c.Tag == tag) is { } cand)
        {
            return new(tag, cand.Accepted ? MissingCause.Found : MissingCause.Rejected, cand);
        }
        return new(tag, vocabularyTerms.Contains(tag) ? MissingCause.NotProposed : MissingCause.NotInVocabulary, null);
    }
}

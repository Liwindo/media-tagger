namespace Medientagger.Core;

/// <summary>
/// Suggestions for the review view's option "all analysed files": proposals of the AI that the checks rejected, offered
/// so the user can add one with a click as an own tag (the user confirms each, nothing is tagged by itself). Only content
/// terms and meme topics of the term list in effect (<see cref="Vocabulary.Load"/> with
/// <see cref="Vocabulary.WithDisabled"/>): they hold no name (every word occurs once in the file, a declined name is no
/// term), no blocked term and nothing of a switched-off area, so no name, image type, blocked, removed or switched-off
/// term is ever suggested. Never a tag the user marked wrong for this file or one the file already has.
/// </summary>
public static class TagSuggestions
{
    /// <summary>The less certain model must have said at least this (below the other model's veto it clearly said no).</summary>
    public const double MinProbability = 0.5;

    /// <summary>At most this many suggestions per file.</summary>
    public const int Max = 3;

    private static readonly StringComparer Tags = StringComparer.OrdinalIgnoreCase; // the server compares lower-cased tags

    /// <summary>
    /// The suggestions among <paramref name="candidates"/> (the file's current analysis, in proposal order): the surest
    /// first by the less certain of both models, ties in proposal order.
    /// </summary>
    public static IReadOnlyList<string> For(IEnumerable<Candidate> candidates, Vocabulary vocab, IEnumerable<string> wrong, IEnumerable<string> present)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(vocab);
        var excluded = wrong.Concat(present).ToHashSet(Tags);
        var content = vocab.CategoryTerms.ToHashSet(StringComparer.Ordinal);
        var topics = vocab.MemeTopics.ToHashSet(StringComparer.Ordinal);
        return [.. candidates
            .Select((c, i) => (c, i, p: Math.Min(c.PVerify ?? 0, c.PCross ?? 1)))
            .Where(x => !x.c.Accepted && x.p >= MinProbability
                        && (x.c.Kind == CandidateKind.Content ? content.Contains(x.c.Tag) : x.c.Kind == CandidateKind.Topic && topics.Contains(x.c.Tag))
                        && !excluded.Contains(x.c.Tag))
            .OrderByDescending(x => x.p)
            .ThenBy(x => x.i)
            .Select(x => x.c.Tag)
            .Distinct(Tags)
            .Take(Max)];
    }
}

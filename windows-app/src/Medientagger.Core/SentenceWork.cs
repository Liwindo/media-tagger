namespace Medientagger.Core;

/// <summary>
/// What the sentence step and the name rule leave to do, for the overview: analysed files of the selection that get only
/// their sentence (and about how long), sentences of the sample without a judgement, and how many analysed files switching
/// on "names on every image type" would analyse again (and about how long). Times from what this PC measured; null while
/// nothing is measured.
/// </summary>
public sealed record SentenceWork(int DescribeOnly, TimeSpan? DescribeOnlyTime, int ToJudge, int NamesAgain, TimeSpan? NamesAgainTime)
{
    public static SentenceWork Of(Catalog catalog, AppContextInfo ctx, ErrorLimit limit)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ctx);
        var files = FileSelection.Of(catalog.Files(), ctx.Config, FileSelection.FilterFor(catalog, ctx.Config));
        var needing = catalog.NeedingAnalysis(files, ctx.PipelineVersion).Select(f => f.Id).ToHashSet();
        var describeOnly = ctx.DescriptionVersion is { } version ? catalog.NeedingDescription(files, version).Count(f => !needing.Contains(f.Id)) : 0;
        var sentences = DescriptionReviewStats.Of(catalog, limit, ctx.DescriptionVersion);
        var namesAgain = ctx.Config.Analysis.NamesOnAllTypes ? 0
            : catalog.AnalysedWithOtherPipeline(ctx.PipelineVersionWith(ctx.Config.Analysis with { NamesOnAllTypes = true }));
        return new SentenceWork(describeOnly, RunEstimate.Remaining(describeOnly, catalog.DescriptionTime().AverageMs),
            sentences.ToReview - sentences.Reviewed, namesAgain, RunEstimate.Remaining(namesAgain, catalog.AnalysisTime().AverageMs));
    }
}

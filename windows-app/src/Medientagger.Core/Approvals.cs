namespace Medientagger.Core;

/// <summary>A name waiting for the user's decision: how the models named it, which kind, on how many files.</summary>
public sealed record PendingName(string Name, NameKind Kind, int Files);

/// <summary>What the approval page lists (decisions are written by <see cref="VocabularyFile"/>).</summary>
public static class Approvals
{
    public static NameKind ToNameKind(CandidateKind kind) => kind switch
    {
        CandidateKind.Franchise => NameKind.Franchise,
        CandidateKind.Celebrity => NameKind.Celebrity,
        CandidateKind.Template => NameKind.Template,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The area a kind of name belongs to (switched off = its names are not listed).</summary>
    public static AnalysisArea AreaOf(NameKind kind) => kind switch
    {
        NameKind.Franchise => AnalysisArea.Franchises,
        NameKind.Celebrity => AnalysisArea.Celebrities,
        _ => AnalysisArea.Templates,
    };

    /// <summary>
    /// Unknown names the models proposed that are neither in the vocabulary (any spelling, aliases, blocked terms
    /// included) nor declined - most files first. Spellings that only differ in letter case are one entry; its kind is
    /// the one named most often. Names of switched-off areas are not listed.
    /// </summary>
    public static IReadOnlyList<PendingName> Pending(Catalog catalog, Vocabulary vocab) =>
        [.. catalog.AllUnknownNames()
            .Where(u => u.Kind is CandidateKind.Franchise or CandidateKind.Celebrity or CandidateKind.Template && !vocab.IsDecided(u.Name))
            .GroupBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new PendingName(
                g.GroupBy(u => u.Name, StringComparer.Ordinal).OrderByDescending(s => s.Count()).ThenBy(s => s.Key, StringComparer.Ordinal).First().Key,
                ToNameKind(g.GroupBy(u => u.Kind).OrderByDescending(k => k.Count()).ThenBy(k => k.Key).First().Key),
                g.Select(u => u.File).Distinct().Count()))
            .Where(p => vocab.IsAreaEnabled(AreaOf(p.Kind)))
            .OrderByDescending(p => p.Files).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>imgflip templates that are not decided yet (not a term, alias or declined name); none while templates are switched off.</summary>
    public static IReadOnlyList<string> NewTemplates(IEnumerable<string> templates, Vocabulary vocab) =>
        vocab.IsAreaEnabled(AnalysisArea.Templates) ? [.. templates.Where(t => !vocab.IsDecided(t))] : [];
}

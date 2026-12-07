using System.Security.Cryptography;
using System.Text;

namespace Medientagger.Core;

/// <summary>
/// The two models a pipeline uses, with Ollama's digest of each ("digest"
/// in /api/tags; another digest under the same name = another model). Part of the pipeline version: another pair means
/// every file is analysed again and the sample has to be reviewed again before anything is uploaded (the release
/// belongs to the pipeline). The measured pair (pipeline p5) adds nothing to the version, so the analyses made with it
/// stay valid without touching the database.
/// </summary>
public sealed record ModelIdentity(string Propose, string? ProposeDigest, string Verify, string? VerifyDigest)
{
    /// <summary>The pair of the measurement, with the digests of the measured models.</summary>
    public static ModelIdentity Measured { get; } = new(
        "qwen3-vl:8b-instruct", "70e58e37beb15464e19aa903dedb2cba828b89c0fb186f75ff2738c7347b96eb",
        "gemma4:12b", "6114515d63c17436a7c0417d82820ac65ad643e2806c5a3c89cb62846436ed0b");

    /// <summary>The configured models with the digests last read from Ollama (a model missing there: digest unknown).</summary>
    public static ModelIdentity From(OllamaSettings models, IReadOnlyDictionary<string, string>? digests)
    {
        ArgumentNullException.ThrowIfNull(models);
        string? Of(string model) => digests is not null && digests.TryGetValue(model, out var d) ? Normalize(d) : null;
        return new ModelIdentity(models.ProposeModel, Of(models.ProposeModel), models.VerifyModel, Of(models.VerifyModel));
    }

    /// <summary>A digest as Ollama reports it, lower case, without a "sha256:" prefix; null if it is not one.</summary>
    public static string? Normalize(string? digest)
    {
        var d = digest?.Trim().ToLowerInvariant();
        if (d is not null && d.StartsWith("sha256:", StringComparison.Ordinal))
        {
            d = d["sha256:".Length..];
        }
        return d is { Length: 64 } && d.All(char.IsAsciiHexDigitLower) ? d : null;
    }

    /// <summary>Both digests are known - a run needs that (it never analyses with a model it cannot name exactly).</summary>
    public bool Known => ProposeDigest is not null && VerifyDigest is not null;

    /// <summary>The configured models of which Ollama reported no digest (not installed).</summary>
    public IReadOnlyList<string> Unknown => [.. new[] { (Propose, ProposeDigest), (Verify, VerifyDigest) }.Where(m => m.Item2 is null).Select(m => m.Item1).Distinct()];

    /// <summary>
    /// "" for the measured pair, else "-m" + 8 hex digits of a hash over names and digests. A digest not read yet counts
    /// as the measured one for the measured names: only the pages use such a version (before Ollama ever answered on this
    /// PC); a run reads the digests first and refuses to start without them (<see cref="Known"/>).
    /// </summary>
    public string VersionSuffix => IsMeasured
        ? ""
        : "-m" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Propose}@{ProposeDigest ?? "?"}\n{Verify}@{VerifyDigest ?? "?"}")))[..8];

    private bool IsMeasured =>
        Propose == Measured.Propose && Verify == Measured.Verify
        && (ProposeDigest is null || ProposeDigest == Measured.ProposeDigest)
        && (VerifyDigest is null || VerifyDigest == Measured.VerifyDigest);

    /// <summary>For the log: names with the first 12 digits of each digest ("?" = not read).</summary>
    public string Describe() => $"{Propose} ({Short(ProposeDigest)}), {Verify} ({Short(VerifyDigest)})";

    private static string Short(string? digest) => digest is null ? "?" : digest[..12];

    /// <summary>
    /// The models' part of a pipeline version: its <see cref="VersionSuffix"/> ("-m" + 8 hex digits at the end), "" for
    /// the measured pair. A sample reviewed with other models never
    /// releases these ones (<see cref="Catalog.TrialReviewsOfOtherModels"/>).
    /// </summary>
    public static string PartOf(string pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var at = pipeline.Length - 10;
        return at >= 0 && pipeline[at] == '-' && pipeline[at + 1] == 'm' && pipeline[(at + 2)..].All(char.IsAsciiHexDigitLower) ? pipeline[at..] : "";
    }

    /// <summary>The same as <see cref="PartOf"/> in SQL, for a pipeline column of the catalog.</summary>
    internal static string SqlPartOf(string column) =>
        $"CASE WHEN {column} GLOB '*-m[0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f][0-9a-f]' THEN substr({column}, -10) ELSE '' END";
}

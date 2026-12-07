namespace Medientagger.Core;

/// <summary>Why a file of the selected folders is left out.</summary>
public enum Exclusion
{
    None,
    /// <summary>Its format is switched off.</summary>
    FormatOff,
    /// <summary>Larger than the limit of its kind (photos, RAW, videos).</summary>
    TooLarge,
    /// <summary>A RAW file whose camera picture (JPEG or HEIC of the same name in the same folder) is tagged instead.</summary>
    RawTwin,
    /// <summary>A RAW file while no RAW review round has passed yet.</summary>
    RawNotReviewed,
}

/// <summary>
/// Which catalog files the full run, the trial sample and the uploads may use: a format switched
/// on, within the size limit of its kind, no RAW file next to its camera picture, and RAW files only after their own
/// review round passed (<see cref="RawReleaseState"/>). One filter for every place, so that a RAW file is never analysed
/// or uploaded before its release.
/// </summary>
public sealed class FileFilter
{
    private readonly FileSettings _files;
    private readonly bool _rawReleased;
    private readonly HashSet<string> _pictureStems;

    private FileFilter(FileSettings files, bool rawReleased, HashSet<string> pictureStems) =>
        (_files, _rawReleased, _pictureStems) = (files, rawReleased, pictureStems);

    /// <param name="catalogFiles">the catalog (for the camera pictures next to RAW files; missing files do not count)</param>
    /// <param name="files">the user's formats and limits</param>
    /// <param name="rawReleased">a RAW review round passed (<see cref="RawReleaseState.Released"/>)</param>
    public static FileFilter For(IEnumerable<CatalogFile> catalogFiles, FileSettings files, bool rawReleased)
    {
        ArgumentNullException.ThrowIfNull(catalogFiles);
        ArgumentNullException.ThrowIfNull(files);
        // a camera picture counts only if its own format is tagged - otherwise the RAW file is the only one of the photo
        var stems = catalogFiles
            .Where(f => f.Status != FileStatus.Missing && MediaFormats.IsTwinFormat(f.RemotePath) && files.Knows(f.RemotePath))
            .Select(f => Stem(f.RemotePath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new FileFilter(files, rawReleased, stems);
    }

    /// <summary>The same filter for the RAW review round itself: RAW files count before their release.</summary>
    public FileFilter ForRawReview() => new(_files, true, _pictureStems);

    public Exclusion Check(CatalogFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (MediaFormats.Of(file.RemotePath) is not { } format || !_files.IsOn(format))
        {
            return Exclusion.FormatOff;
        }
        if (_files.IsTooLarge(format, file.Size))
        {
            return Exclusion.TooLarge;
        }
        if (format.Group == FormatGroup.Raw)
        {
            if (_pictureStems.Contains(Stem(file.RemotePath)))
            {
                return Exclusion.RawTwin;
            }
            if (!_rawReleased)
            {
                return Exclusion.RawNotReviewed;
            }
        }
        return Exclusion.None;
    }

    public bool Allows(CatalogFile file) => Check(file) == Exclusion.None;

    /// <summary>A file the full run takes now or after the RAW review round - what the overview counts (a format switched
    /// off, a file above its limit or a RAW file next to its camera picture is never analysed).</summary>
    public bool IsPlanned(CatalogFile file) => Check(file) is Exclusion.None or Exclusion.RawNotReviewed;

    /// <summary>"/Fotos/2024/DSC0001" for "/Fotos/2024/DSC0001.ARW": folder and name without the extension.</summary>
    private static string Stem(string remotePath)
    {
        var dot = remotePath.LastIndexOf('.');
        return dot > remotePath.LastIndexOf('/') ? remotePath[..dot] : remotePath;
    }
}

/// <summary>What the selection holds after the filter, and how many files of the selected folders were left out why.</summary>
public sealed record SelectionCounts(int Files, int TooLarge, int RawTwins, int RawNotReviewed);

public static class FileSelection
{
    /// <summary>Files inside the selected folders (minus exclusions), not missing.</summary>
    public static IEnumerable<CatalogFile> InFolders(IEnumerable<CatalogFile> files, AppConfig cfg) =>
        files.Where(f => f.Status != FileStatus.Missing && Catalog.InScope(f.RemotePath, cfg.SelectedFolders) && !Catalog.InScope(f.RemotePath, cfg.ExcludedFolders));

    /// <summary>The files a full run works on: in the selected folders and allowed by the filter, folder by folder.</summary>
    public static List<CatalogFile> Of(IEnumerable<CatalogFile> files, AppConfig cfg, FileFilter filter) =>
        [.. InFolders(files, cfg).Where(filter.Allows).OrderBy(f => f.RemotePath, StringComparer.Ordinal)];

    /// <summary>The counts for the analysis page (files of a format switched off are not counted: the user chose that).</summary>
    public static SelectionCounts Count(IEnumerable<CatalogFile> files, AppConfig cfg, FileFilter filter)
    {
        int ok = 0, tooLarge = 0, twins = 0, waiting = 0;
        foreach (var f in InFolders(files, cfg))
        {
            switch (filter.Check(f))
            {
                case Exclusion.None: ok++; break;
                case Exclusion.TooLarge: tooLarge++; break;
                case Exclusion.RawTwin: twins++; break;
                case Exclusion.RawNotReviewed: waiting++; break;
                default: break;
            }
        }
        return new SelectionCounts(ok, tooLarge, twins, waiting);
    }

    /// <summary>The RAW files a RAW review round may draw from: in the selected folders, format on, within the limit, no twin.</summary>
    public static IEnumerable<CatalogFile> RawCandidates(IEnumerable<CatalogFile> files, AppConfig cfg, FileFilter filter)
    {
        var review = filter.ForRawReview();
        return InFolders(files, cfg).Where(f => MediaFormats.Of(f.RemotePath)?.Group == FormatGroup.Raw && review.Allows(f));
    }

    /// <summary>The filter for this catalog and configuration, with the RAW release read from the catalog.</summary>
    public static FileFilter FilterFor(Catalog catalog, AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(cfg);
        return FileFilter.For(catalog.Files(), cfg.Files, RawReleaseState.Of(catalog, cfg.Analysis.ErrorLimit).Released);
    }
}

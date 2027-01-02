using System.Windows.Media.Imaging;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>One frame of a preview and its name for screen readers ("Preview 2 of 4"; a single picture: "Preview") -
/// computed when the frame is shown, in the window's language.</summary>
internal sealed record PreviewFrame(BitmapSource Image, string Name)
{
    public override string ToString() => Name; // UI Automation name

    public static IReadOnlyList<PreviewFrame>? Of(IReadOnlyList<BitmapSource>? frames) =>
        frames?.Select((f, i) => new PreviewFrame(f, frames.Count == 1 ? Strings.Review_PreviewImage
            : L10n.Format(Strings.Review_PreviewFrame, i + 1, frames.Count))).ToList();
}

/// <summary>
/// The frames the models see (an image, or the stills of a video), decoded off the UI thread and kept only in memory -
/// they never leave the PC. A few recent files stay cached (also while still loading). Review view and "Dateien" page
/// at the size the models get; the picture cards of the page "Start" smaller and <paramref name="quiet"/>: a file
/// without a preview there is no news worth a warning on every visit (the card shows no picture).
/// </summary>
internal sealed class PreviewCache(AppSession session, string logArea, int capacity = 8, int edge = PreviewCache.Edge, bool quiet = false)
{
    /// <summary>Same size the models get.</summary>
    public const int Edge = 1024;

    private readonly Dictionary<long, Task<(IReadOnlyList<BitmapSource>? Frames, string? Error)>> _frames = [];
    private readonly LinkedList<long> _order = new();

    public Task<(IReadOnlyList<BitmapSource>? Frames, string? Error)> Get(CatalogFile file)
    {
        if (_frames.TryGetValue(file.Id, out var cached))
        {
            return cached;
        }
        var account = session.Context?.Account;
        var files = session.Context?.Config.Files;
        var log = session.Log;
        var task = account is null
            ? Task.FromResult(((IReadOnlyList<BitmapSource>?)null, (string?)Strings.Review_NoAccount))
            : Task.Run(() =>
            {
                try
                {
                    var jpegs = AnalysisRunner.PreviewFrames(account, file, edge, files);
                    return ((IReadOnlyList<BitmapSource>?)[.. jpegs.Select(ToBitmap)], (string?)null);
                }
                catch (Exception e) when (e is ImageException or IOException or UnauthorizedAccessException)
                {
                    if (!quiet)
                    {
                        log.Warn(logArea, $"No preview for {file.RemotePath}: {e.Message}");
                    }
                    // the window speaks the UI language: the message of ImageException is English (skip reason, log), and
                    // the texts of IO errors come from .NET (no exception texts in the window)
                    return (null, e is ImageException image ? image.Text.Ui : Strings.Review_PreviewUnreadable);
                }
            });
        _frames[file.Id] = task;
        _order.AddLast(file.Id);
        while (_order.Count > capacity)
        {
            _frames.Remove(_order.First!.Value);
            _order.RemoveFirst();
        }
        return task;
    }

    private static BitmapSource ToBitmap(byte[] jpeg)
    {
        var b = new BitmapImage();
        b.BeginInit();
        b.CacheOption = BitmapCacheOption.OnLoad;
        b.StreamSource = new MemoryStream(jpeg);
        b.EndInit();
        b.Freeze();
        return b;
    }
}

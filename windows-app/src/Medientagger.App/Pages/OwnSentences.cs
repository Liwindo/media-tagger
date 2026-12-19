using Medientagger.Core;

namespace Medientagger.App.Pages;

/// <summary>
/// The user's own sentence of a file, the same on the review page and on the page "Dateien": stored or taken back here,
/// sent to Nextcloud by the page right after (<see cref="ManualTagSync"/>, also later by itself).
/// </summary>
internal static class OwnSentences
{
    /// <summary>
    /// Stores <paramref name="text"/> as the user's own sentence of <paramref name="file"/>, or takes it back (null) - the
    /// models' sentence then follows with the next run, also in the background.
    /// </summary>
    public static async Task SaveAsync(AppSession session, long file, string? text, string area)
    {
        await Task.Run(() =>
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            if (text is null)
            {
                c.RemoveOwnDescription(file);
            }
            else
            {
                c.SetOwnDescription(file, text, DateTimeOffset.UtcNow);
            }
        });
        session.Log.Info(area, text is null ? $"Own sentence taken back (file {file})" : $"Own sentence saved (file {file})");
        if (text is null)
        {
            session.Background.CompareSoon();
        }
    }

    /// <summary>The own sentence of <paramref name="file"/> is not in Nextcloud yet.</summary>
    public static Task<bool> WaitingAsync(long file) => Task.Run(() =>
    {
        using var c = Catalog.Open(MedientaggerPaths.Database);
        return c.PendingOwnDescriptions().Any(p => p.File == file);
    });
}

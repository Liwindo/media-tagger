using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>
/// What the window says about an error. Only reasons written for the user and
/// translated reach the window: exceptions thrown with a <see cref="LocalText"/>. The message of any other exception is
/// .NET's or the program's technical English; the window then shows the caller's fallback, which points to the log,
/// and the log keeps the details. ErrorTextTests check that no other code of the app puts an
/// exception message into the window.
/// </summary>
internal static class ErrorText
{
    /// <summary>The translated reason of <paramref name="e"/>, or null when it has none for the window.</summary>
    public static string? Reason(Exception e) => e switch
    {
        ConfigException { Text: { } text } => text.Ui,
        PlaceException place => place.Text.Ui,
        UploadLockedException locked => locked.Text.Ui,
        ImageException image => image.Text.Ui,
        _ => null,
    };

    /// <summary>"✗ " and the translated reason, or <paramref name="fallback"/> (a resource text with its own "✗").</summary>
    public static string Line(Exception e, string fallback) => Reason(e) is { } reason ? "✗ " + reason : fallback;
}

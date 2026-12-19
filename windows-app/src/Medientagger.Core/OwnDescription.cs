namespace Medientagger.Core;

/// <summary>
/// The user's own sentence for a file (written in the review view's option "all analysed files" or on the page
/// "Dateien"): one line like the sentence of the models, at most <see cref="MaxLength"/> characters. It goes to the server
/// as the user's own (source "manual", <see cref="TagUploader"/>, <see cref="ManualTags.SyncPendingAsync"/>); no sentence
/// of the models replaces it, neither in the catalog nor on the server.
/// </summary>
public static class OwnDescription
{
    public const int MaxLength = DescriptionStep.MaxLength;

    /// <summary>
    /// The text as it is stored and sent: valid characters only (no unpaired surrogates, no control characters), one
    /// line, at most <see cref="MaxLength"/> characters. "" = nothing that could be kept.
    /// </summary>
    public static string Clean(string? text) => DescriptionStep.Clean(ImageText.ForServer(text));
}

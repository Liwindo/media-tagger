namespace Medientagger.Core;

/// <summary>
/// Where users can support the Medientagger: the program leads to a donation page where anyone can donate without an
/// account (card, Apple Pay, Google Pay, PayPal). With a page, the sidebar entry "Support", the donation part of the
/// card "About" and the thanks after the first finished full run appear.
/// </summary>
public static class Sponsoring
{
    /// <summary>The donation page (https only).</summary>
    public const string Page = "https://ko-fi.com/liwindo";

    /// <summary>The donation page, or null while there is none (or it is not an https address).</summary>
    public static Uri? PageUri => ParsePage(Page);

    internal static Uri? ParsePage(string page) =>
        Uri.TryCreate(page, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;
}

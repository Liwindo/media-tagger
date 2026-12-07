using System.Globalization;

namespace Medientagger.Core.Texts;

/// <summary>
/// UI language. English is the base; German exists twice like in Nextcloud: "de" (informal,
/// Du) and "de-DE" (formal, Sie). The language follows the Nextcloud account (reported by the server app), before that
/// Windows; the setup page can fix it. A change applies at once (the window is rebuilt). The log is always English and is
/// never translated.
/// </summary>
public static class L10n
{
    public const string Auto = "auto";
    public const string English = "en";
    public const string German = "de";
    public const string GermanFormal = "de-DE";

    /// <summary>Windows' display language, captured before this class changes the UI culture for the first time.</summary>
    public static CultureInfo Windows { get; }

    static L10n()
    {
        Windows = CultureInfo.CurrentUICulture;
        Current = FromWindows(Windows);
    }

    /// <summary>
    /// The window languages - the ONE place to add a language (further languages without much
    /// rewriting): a row here plus Texts/Strings.&lt;Code&gt;.resx with every text (TextsTests checks completeness).
    /// The first row whose language part matches is used for other variants (de_AT → "de"); English is the fallback.
    /// </summary>
    public static IReadOnlyList<UiLanguage> All { get; } =
    [
        new(English, "en", "English"),
        new(German, "de", "Deutsch (Persönlich: Du)"),
        new(GermanFormal, "de_DE", "Deutsch (Förmlich: Sie)"),
    ];

    /// <summary>The fixed choices (besides <see cref="Auto"/>): the culture names of <see cref="All"/>.</summary>
    public static IReadOnlyList<string> Languages { get; } = [.. All.Select(l => l.Code)];

    /// <summary>The name of a window language in itself ("English", "Deutsch (Persönlich: Du)"), like Nextcloud shows it.</summary>
    public static string NameOf(string code) => All.FirstOrDefault(l => l.Code == code)?.Name ?? code;

    private static string LanguagePart(string code) => code.Split('-', '_')[0];

    /// <summary>The language in effect right now (one of <see cref="Languages"/>).</summary>
    public static string Current { get; private set; }

    /// <summary>
    /// A Nextcloud language code as ours: "de" → Du, "de_DE" → Sie, other German variants → Du, anything else → English
    /// (Nextcloud's own fallback for untranslated texts). Null or empty → null (the account's language is unknown).
    /// </summary>
    public static string? FromNextcloud(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }
        var c = code.Trim().Replace('-', '_');
        return All.FirstOrDefault(l => l.NextcloudCode.Equals(c, StringComparison.OrdinalIgnoreCase))?.Code
            ?? All.FirstOrDefault(l => LanguagePart(l.Code).Equals(LanguagePart(c), StringComparison.OrdinalIgnoreCase))?.Code
            ?? English;
    }

    /// <summary>
    /// A Windows display language as ours, matched the way Nextcloud matches a browser language: an exact row (de-DE →
    /// Sie), else the first row of the same language (any other German → Du), else English.
    /// </summary>
    public static string FromWindows(CultureInfo ui) =>
        All.FirstOrDefault(l => l.Code.Equals(ui.Name, StringComparison.OrdinalIgnoreCase))?.Code
        ?? All.FirstOrDefault(l => LanguagePart(l.Code).Equals(ui.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))?.Code
        ?? English;

    /// <summary>The language to use: the setting if it names one, else the account's, else Windows'.</summary>
    public static string Resolve(string? setting, string? accountLanguage, CultureInfo windows) =>
        setting is not null && Languages.Contains(setting) ? setting
        : FromNextcloud(accountLanguage) ?? FromWindows(windows);

    /// <summary>Makes <paramref name="language"/> the UI language of this thread and of all threads started later.</summary>
    public static void Apply(string language)
    {
        if (!Languages.Contains(language))
        {
            throw new ArgumentException("Unknown language: " + language, nameof(language));
        }
        var c = CultureInfo.GetCultureInfo(language);
        CultureInfo.DefaultThreadCurrentUICulture = c;
        CultureInfo.CurrentUICulture = c;
        Current = language;
    }

    /// <summary>Fills a translated text; numbers and dates follow Windows' regional format.</summary>
    public static string Format(string text, params object?[] args) => string.Format(CultureInfo.CurrentCulture, text, args);

    /// <summary>
    /// Singular or plural ("{0} file" / "{0} files"); English and German both have exactly these two forms (a language
    /// with more forms would need Nextcloud-style plural rules here).
    /// </summary>
    public static string Plural(long n, string one, string other) =>
        string.Format(CultureInfo.CurrentCulture, n == 1 ? one : other, n);

    /// <summary>The English text of a resource - for the log, which is never translated.</summary>
    public static string InEnglish(string key, params object?[] args)
    {
        var text = Find(key, CultureInfo.InvariantCulture);
        return args.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, args);
    }

    /// <summary>A resource in the current UI language, filled with <paramref name="args"/>.</summary>
    public static string Text(string key, params object?[] args)
    {
        var text = Find(key, CultureInfo.CurrentUICulture);
        return args.Length == 0 ? text : Format(text, args);
    }

    /// <summary>A text of Strings*.resx.</summary>
    private static string Find(string key, CultureInfo culture) =>
        Strings.ResourceManager.GetString(key, culture)
        ?? throw new ArgumentException("Unknown text: " + key, nameof(key));
}

/// <summary>One window language: .NET culture name of its resources, Nextcloud's code, its name in itself.</summary>
public sealed record UiLanguage(string Code, string NextcloudCode, string Name);

/// <summary>A message for the window (current language) that is also logged (always English).</summary>
public sealed record LocalText(string Ui, string English)
{
    public static LocalText Of(string key, params object?[] args) =>
        new(L10n.Text(key, args), L10n.InEnglish(key, args));

    /// <summary>Text that is the same in every language (model output, paths, numbers).</summary>
    public static LocalText Raw(string text) => new(text, text);

    public override string ToString() => Ui;
}

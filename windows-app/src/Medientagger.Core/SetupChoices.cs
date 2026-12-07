using System.Text.Json;

namespace Medientagger.Core;

/// <summary>
/// What the user chose in the Setup.exe: on a new installation its page "Privacy" shows the privacy notice and asks
/// whether the program may look for updates once a week (a transfer to a system the user did not name is shown during the
/// installation and can be switched off there, as SignPath's conditions ask). The installer writes the
/// answer next to the program (<see cref="FileName"/>, e.g. <c>{"updateCheck": false}</c>); the program takes it over at
/// its next start and deletes the file. An update over an existing installation writes no file: the setting stays.
/// </summary>
public static class SetupChoices
{
    public const string FileName = "setup-choices.json";

    /// <summary>
    /// Takes the installer's choice over into <paramref name="settings"/> and saves them to <paramref name="settingsFile"/>,
    /// then deletes the file. Returns the line for the log, or null when there was no file. A file that cannot be read as
    /// a choice is deleted without changing anything (the setting keeps its value).
    /// </summary>
    public static string? Apply(string programDir, LocalSettings settings, string settingsFile)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = Path.Combine(programDir, FileName);
        if (!File.Exists(path))
        {
            return null;
        }
        bool? choice;
        try
        {
            choice = Read(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Choice of the setup not read ({e.Message}) - the setting stays";
        }
        string line;
        if (choice is { } on)
        {
            settings.UpdateCheck = on;
            settings.Save(settingsFile); // before the file goes: a failed save leaves the choice for the next start
            line = on ? "Choice of the setup: update check on (weekly)" : "Choice of the setup: update check off";
        }
        else
        {
            line = "Choice of the setup not understood - ignored, the setting stays";
        }
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            line += $" (file not deleted: {e.Message})";
        }
        return line;
    }

    /// <summary>The value of "updateCheck" in the installer's file; null if it is not a JSON object with that boolean.</summary>
    internal static bool? Read(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("updateCheck", out var v)
                && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

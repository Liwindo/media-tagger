namespace Medientagger.App;

/// <summary>
/// Programs of Windows the app starts, always with their full path (SECURITY.md): a bare name lets Windows
/// look in the app's folder and the working folder first, where another program of that name could lie.
/// </summary>
internal static class WindowsPrograms
{
    /// <summary>The Explorer from the Windows folder (opens a folder; the folder is passed as one argument).</summary>
    public static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>The editor from System32 (shows a text file).</summary>
    public static string Notepad => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
}

using Microsoft.Win32;

namespace Medientagger.Core;

/// <summary>Minimal access to the per-user "Run" key (abstracted for tests).</summary>
public interface IRunKey
{
    string? ReadValue(string name);

    void WriteValue(string name, string value);

    void RemoveValue(string name);
}

/// <summary>
/// "Start with Windows" for the current user only: HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// No admin rights, no scheduled task. The entry points to the installed exe (quoted) plus <see cref="Argument"/>,
/// so the app knows it was started automatically and opens minimized.
/// </summary>
public sealed class Autostart
{
    public const string ValueName = "Medientagger";
    public const string Argument = "--autostart";

    private readonly IRunKey _key;
    private readonly string _exePath;

    public Autostart(IRunKey key, string exePath)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(exePath) || !Path.IsPathFullyQualified(exePath) || exePath.Contains('"', StringComparison.Ordinal)
            || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Autostart needs the full path of the installed .exe", nameof(exePath));
        }
        _key = key;
        _exePath = exePath;
    }

    public string Command => $"\"{_exePath}\" {Argument}";

    /// <summary>True only if the entry exists AND points to this exe (a stale entry of an old install counts as off).</summary>
    public bool IsEnabled => string.Equals(_key.ReadValue(ValueName), Command, StringComparison.OrdinalIgnoreCase);

    public void Set(bool enabled)
    {
        if (enabled)
        {
            _key.WriteValue(ValueName, Command);
        }
        else
        {
            _key.RemoveValue(ValueName);
        }
    }
}

public sealed class CurrentUserRunKey : IRunKey
{
    private const string Path = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? ReadValue(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Path, writable: false);
        return k?.GetValue(name) as string;
    }

    public void WriteValue(string name, string value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Path, writable: true);
        k.SetValue(name, value, RegistryValueKind.String);
    }

    public void RemoveValue(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Path, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }
}

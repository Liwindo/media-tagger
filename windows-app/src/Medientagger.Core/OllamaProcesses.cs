using System.Diagnostics;

namespace Medientagger.Core;

/// <summary>A running process of this Windows session: its id, name (without ".exe"), program file and local start time.</summary>
public sealed record OllamaProcess(int Id, string Name, string Path, DateTime Started);

/// <summary>
/// Ollama's processes in this Windows session, for <see cref="OllamaLauncher.EndInstallerStartedAsync"/>: the server
/// ("ollama.exe") and Ollama's own tray app ("ollama app.exe"), which starts a server of its own.
/// </summary>
public static class OllamaProcesses
{
    public const string Server = "ollama";
    public const string App = "ollama app";

    /// <summary>The running Ollama server and app processes of this session.</summary>
    public static IReadOnlyList<OllamaProcess> List() => List([App, Server]);

    /// <summary>
    /// The running processes with these names in this session; processes of other accounts or sessions, and those that
    /// ended meanwhile, are left out (their file and start time are not readable).
    /// </summary>
    internal static IReadOnlyList<OllamaProcess> List(IEnumerable<string> names)
    {
        using var self = Process.GetCurrentProcess();
        var found = new List<OllamaProcess>();
        foreach (var name in names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        if (p.SessionId == self.SessionId && p.MainModule?.FileName is { } file)
                        {
                            found.Add(new OllamaProcess(p.Id, p.ProcessName, file, p.StartTime));
                        }
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        // ended meanwhile, or not readable (another account): never ours to end
                    }
                }
            }
        }
        return found;
    }

    /// <summary>
    /// Ends the process with everything it started - only if the id still belongs to the same process (name and start
    /// time; Windows reuses ids). False if it was gone or is another process now.
    /// </summary>
    public static bool End(OllamaProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            using var p = Process.GetProcessById(process.Id);
            if (!string.Equals(p.ProcessName, process.Name, StringComparison.OrdinalIgnoreCase) || p.StartTime != process.Started)
            {
                return false;
            }
            p.Kill(entireProcessTree: true);
            p.WaitForExit(10_000);
            return true;
        }
        catch (ArgumentException)
        {
            return false; // gone
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false; // ended meanwhile, or not ours to end
        }
    }
}

using System.Diagnostics;

namespace Medientagger.Core;

public enum OllamaStart
{
    AlreadyRunning,
    Started,
    NotInstalled,
    Failed,
}

/// <summary>
/// Starts a local Ollama server ("ollama serve", hidden) when none is answering, so Ollama's own autostart can be
/// switched off. The child process gets OLLAMA_HOST set to the configured loopback address, so it never listens on
/// the network, and LLAMA_ARG_CACHE_RAM=0, so its model processes keep no prompt cache in RAM (<see cref="OllamaMemory"/>).
/// Only a server started here is stopped again on <see cref="Dispose"/> (whole process tree, frees the GPU;
/// unless the user switched <see cref="Bind"/> off);
/// an Ollama that was already running is left alone.
/// </summary>
public sealed class OllamaLauncher : IDisposable
{
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>When our server ended at once: how long another one gets to answer before the start counts as failed.</summary>
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);

    private readonly Uri _host;
    private readonly Func<CancellationToken, Task<bool>> _isAlive;
    private readonly Func<ProcessStartInfo, Process?> _start;
    private Process? _started;
    private KillOnCloseJob? _job;

    private bool _bind = true;

    /// <summary>The started server is in our job object (whether that ends it on a crash depends on <see cref="Bind"/>).</summary>
    public bool InJob { get; private set; }

    /// <summary>Why the server could not be put into the job (null if it was or nothing was started).</summary>
    public string? JobError { get; private set; }

    /// <summary>Process id of the server started here (null if none).</summary>
    public int? ProcessId => _started is { HasExited: false } p ? p.Id : null;

    /// <summary>
    /// User setting (default on): a server started here ends with the Medientagger - on <see cref="Dispose"/> and, via the
    /// job object, also on a crash. Off: it keeps running after the Medientagger ends. Takes effect immediately, also
    /// for a server that is already running.
    /// </summary>
    public bool Bind
    {
        get => _bind;
        set
        {
            _bind = value;
            if (_job is not null)
            {
                try
                {
                    _job.SetKillOnClose(value);
                }
                catch (System.ComponentModel.Win32Exception e)
                {
                    JobError = e.Message;
                }
            }
        }
    }

    /// <summary>A crash of the Medientagger ends the server started here.</summary>
    public bool EndsOnCrash => InJob && _job?.KillOnClose == true;

    public OllamaLauncher(string host, Func<CancellationToken, Task<bool>>? isAlive = null, Func<ProcessStartInfo, Process?>? start = null)
    {
        _host = AppConfig.ValidateOllamaHost(host); // loopback only
        _isAlive = isAlive ?? PingAsync;
        _start = start ?? Process.Start;
    }

    /// <summary>
    /// Ends the left-over model processes (<see cref="ModelProcesses.Orphans"/>) that the server started here left behind
    /// - they are in this launcher's job; any other model process is left alone (another Ollama's or another program's).
    /// </summary>
    public LeftoverResult EndLeftovers(IReadOnlySet<int> orphans) =>
        orphans.Count == 0 ? LeftoverResult.None : ModelProcesses.EndOwn(orphans, pid => _job?.Contains(pid) == true, ModelProcesses.Kill);

    /// <summary>Models folder for a server started here (OLLAMA_MODELS); null = Ollama's own default. A server that
    /// already runs elsewhere keeps its folder.</summary>
    public string? ModelsDir { get; set; }

    public bool StartedByUs => _started is { HasExited: false };

    /// <summary>The Windows variables the last server started here did not get (<see cref="OllamaVariables"/>), as "NAME=value".</summary>
    public IReadOnlyList<string> ResetVariables { get; private set; } = [];

    /// <summary>Ollama's running processes in this session (<see cref="EndInstallerStartedAsync"/>; tests put in their own).</summary>
    public Func<IReadOnlyList<OllamaProcess>> ListProcesses { get; init; } = OllamaProcesses.List;

    /// <summary>Ends one of them with its tree; false if it was gone or is another process now (tests put in their own).</summary>
    public Func<OllamaProcess, bool> EndProcess { get; init; } = OllamaProcesses.End;

    /// <summary>How long Ollama's own app gets after its installer ended to start its server (<see cref="EndInstallerStartedAsync"/>).</summary>
    public TimeSpan InstallerServerWait { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long the ended server gets to stop answering (<see cref="EndInstallerStartedAsync"/>).</summary>
    public TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After Ollama's installer ran (update over our own server; otherwise that Ollama would keep running after Media
    /// Tagger was closed): Ollama's installer ends every Ollama and then
    /// starts Ollama's own tray app, whose server takes the address - not ours, so it was never ended, and it knows neither
    /// the chosen models folder nor the prompt-cache setting. This ends what the installer started: the app and server
    /// processes from the folder of <paramref name="executable"/> that started at or after <paramref name="since"/> (the
    /// app first, it would start its server again). It waits first until a server answers (the app starts it a moment
    /// after the installer ended, at most <see cref="InstallerServerWait"/>) and afterwards until none answers any more
    /// (at most <see cref="StopWait"/>), so <see cref="EnsureRunningAsync"/> can start ours. Processes started before,
    /// from another folder, with another name, or our own server are never touched. Returns the processes it ended.
    /// </summary>
    public async Task<IReadOnlyList<OllamaProcess>> EndInstallerStartedAsync(string executable, DateTime since, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(executable);
        var folder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        var serverWait = DateTime.UtcNow + InstallerServerWait;
        while (!await _isAlive(ct).ConfigureAwait(false) && DateTime.UtcNow < serverWait)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        var own = ProcessId;
        var installed = ListProcesses()
            .Where(p => p.Id != own && p.Started >= since && InFolder(p.Path, folder)
                        && (string.Equals(p.Name, OllamaProcesses.App, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(p.Name, OllamaProcesses.Server, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => string.Equals(p.Name, OllamaProcesses.App, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
        var ended = installed.Where(p => EndProcess(p)).ToList();
        var gone = DateTime.UtcNow + StopWait;
        while (await _isAlive(ct).ConfigureAwait(false) && DateTime.UtcNow < gone)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return ended;
    }

    private static bool InFolder(string file, string folder)
    {
        try
        {
            return string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), folder, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Path of ollama.exe: the per-user install, or ollama on PATH.
    /// </summary>
    public static string? FindExecutable()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
        if (File.Exists(local))
        {
            return local;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ollama.exe");
                if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // malformed PATH entry
            }
        }
        return null;
    }

    public async Task<OllamaStart> EnsureRunningAsync(string? executable, CancellationToken ct = default)
    {
        if (await _isAlive(ct).ConfigureAwait(false))
        {
            return OllamaStart.AlreadyRunning;
        }
        if (executable is null)
        {
            return OllamaStart.NotInstalled;
        }
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
        };
        psi.ArgumentList.Add("serve");
        psi.Environment["OLLAMA_HOST"] = $"{_host.Host}:{_host.Port}"; // loopback only, never 0.0.0.0
        // no prompt cache in RAM for the model processes it starts (OllamaMemory); always, as measured
        psi.Environment[OllamaMemory.CacheVariable] = OllamaMemory.CacheOff;
        if (ModelsDir is not null)
        {
            psi.Environment["OLLAMA_MODELS"] = ModelsDir; // the models folder chosen in the setup
        }
        // Ollama's defaults for what changes the analysis, whatever the Windows account sets (OllamaVariables)
        ResetVariables = OllamaVariables.Reset(psi.Environment);
        _started = _start(psi);
        if (_started is null)
        {
            return OllamaStart.Failed;
        }
        // Tie the server (and the model runners it starts later) to our lifetime: if the Medientagger crashes or is
        // killed, Windows ends them too. Failing here is not fatal (Dispose still stops it on a regular exit).
        try
        {
            _job ??= new KillOnCloseJob(_bind);
            _job.Assign(_started);
            InJob = true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            InJob = false;
            JobError = e.Message;
        }
        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_started.HasExited)
            {
                // Ended at once - usually because another server took the address meanwhile (Ollama's own app right
                // after its installer or at logon). That one is used; nothing of ours runs any more.
                Stop(kill: true);
                var grace = DateTime.UtcNow + ExitGrace;
                while (true)
                {
                    if (await _isAlive(ct).ConfigureAwait(false))
                    {
                        return OllamaStart.AlreadyRunning;
                    }
                    if (DateTime.UtcNow >= grace)
                    {
                        return OllamaStart.Failed;
                    }
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
            if (await _isAlive(ct).ConfigureAwait(false))
            {
                return OllamaStart.Started;
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        Stop(kill: true); // a server that never answered is always removed
        return OllamaStart.Failed;
    }

    /// <summary>
    /// Stops a server this launcher started (e.g. to move its models); a server started elsewhere is never touched.
    /// Returns false if there is none of ours.
    /// </summary>
    public bool StopOwnServer()
    {
        if (!StartedByUs)
        {
            return false;
        }
        Stop(kill: true);
        return true;
    }

    /// <summary>
    /// Stops the server only if this launcher started it and <see cref="Bind"/> is on; unbound it keeps running (the job
    /// handle is closed without the kill flag, so Windows leaves it alone).
    /// </summary>
    public void Dispose() => Stop(kill: _bind);

    private void Stop(bool kill)
    {
        var p = _started;
        _started = null;
        var job = _job;
        _job = null;
        InJob = false;
        if (p is null)
        {
            job?.Dispose();
            return;
        }
        try
        {
            if (kill && !p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(10_000);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
        finally
        {
            p.Dispose();
            job?.Dispose(); // bound: anything still in the job (e.g. a runner) is ended by Windows; unbound: nothing ends
        }
    }

    private async Task<bool> PingAsync(CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = _host,
            Timeout = TimeSpan.FromSeconds(2),
        };
        try
        {
            using var r = await http.GetAsync(new Uri("/api/version", UriKind.Relative), ct).ConfigureAwait(false);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

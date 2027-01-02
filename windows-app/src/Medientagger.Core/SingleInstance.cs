namespace Medientagger.Core;

public enum InstanceCommand
{
    Show,
    Quit,
}

/// <summary>
/// One app instance per Windows session. The first instance owns two named events in the session's "Local\" namespace;
/// a second start only signals "show" (bring the window back from the notification area) or "quit" and exits.
/// Nothing is transmitted besides the signal itself, so there is no data channel between processes.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _show;
    private readonly EventWaitHandle _quit;
    private RegisteredWaitHandle? _showWait;
    private RegisteredWaitHandle? _quitWait;

    private SingleInstance(EventWaitHandle show, EventWaitHandle quit)
    {
        _show = show;
        _quit = quit;
    }

    /// <summary>Becomes the instance, or returns null when another instance with this name is already running.</summary>
    public static SingleInstance? TryAcquire(string name)
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(name, InstanceCommand.Show), out var createdNew);
        if (!createdNew)
        {
            show.Dispose();
            return null;
        }
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, EventName(name, InstanceCommand.Quit));
        return new SingleInstance(show, quit);
    }

    /// <summary>Asks the running instance to show its window or to quit; false if no instance is running.</summary>
    public static bool Signal(string name, InstanceCommand command)
    {
        // The running instance creates "show" first and "quit" right after; retry briefly to cover that gap.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (EventWaitHandle.TryOpenExisting(EventName(name, command), out var ev))
            {
                using (ev)
                {
                    return ev.Set();
                }
            }
            if (!EventWaitHandle.TryOpenExisting(EventName(name, InstanceCommand.Show), out var probe))
            {
                return false; // nobody running
            }
            probe.Dispose();
            Thread.Sleep(50);
        }
        return false;
    }

    /// <summary>
    /// Waits until all these processes have ended, with one deadline for all ("--quit": the installer replaces the
    /// program files right after). False if one of them still runs after <paramref name="timeout"/>.
    /// </summary>
    public static bool WaitForExit(IEnumerable<System.Diagnostics.Process> processes, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        return processes.All(p => p.WaitForExit(Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)));
    }

    /// <summary>
    /// Waits until no instance holds this name any more - an instance frees it when it is disposed, at the end of its
    /// exit. False if the name is still held after <paramref name="timeout"/>.
    /// </summary>
    public static bool WaitForRelease(string name, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (EventWaitHandle.TryOpenExisting(EventName(name, InstanceCommand.Show), out var held))
        {
            held.Dispose(); // holding it would keep the name alive
            if (clock.Elapsed >= timeout)
            {
                return false;
            }
            Thread.Sleep(50);
        }
        return true;
    }

    /// <summary>Callbacks run on a thread-pool thread (marshal to the UI thread yourself).</summary>
    public void Listen(Action onShow, Action onQuit)
    {
        _showWait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);
        _quitWait = ThreadPool.RegisterWaitForSingleObject(_quit, (_, _) => onQuit(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _showWait?.Unregister(null);
        _quitWait?.Unregister(null);
        _show.Dispose();
        _quit.Dispose();
    }

    private static string EventName(string name, InstanceCommand command) =>
        $@"Local\{name}-{(command == InstanceCommand.Show ? "show" : "quit")}";
}

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Session, tray icon and instance lock are disposed in OnExit; the Application object lives exactly as long as the process.")]
public partial class App : Application
{
    /// <summary>Name of the per-session instance lock/signals.</summary>
    public const string InstanceName = "Medientagger";

    /// <summary>Command-line switch: ask a running instance to quit (used by tests and the publish script).</summary>
    public const string QuitArgument = "--quit";

    private AppSession? _session;
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private bool _exiting;

    /// <summary>Process-wide log (also used by handlers that run before/after the session exists).</summary>
    public static AppLog Log { get; } = new(MedientaggerPaths.LogDirectory);

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        CheckBoxGlyph.AlignToFirstLine();
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
            Log.Error("App", "Unexpected error - the program ends", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            Log.Error("App", "Unobserved error in a background task", a.Exception);
            a.SetObserved();
        };
        base.OnStartup(e);

        // Run by the uninstaller (installer) before it removes the program files - no window, no instance lock.
        if (e.Args.Contains(Uninstall.Argument, StringComparer.OrdinalIgnoreCase))
        {
            Shutdown(RunUninstall(e.Args.Contains(Uninstall.DeleteDataArgument, StringComparer.OrdinalIgnoreCase)));
            return;
        }

        var auto = e.Args.Contains(Autostart.Argument, StringComparer.OrdinalIgnoreCase);
        var quit = e.Args.Contains(QuitArgument, StringComparer.OrdinalIgnoreCase);

        // Restart: the previous instance must be gone before the lock is taken (it releases it on exit).
        var wait = Array.IndexOf(e.Args, WaitForArgument);
        if (wait >= 0 && wait + 1 < e.Args.Length && int.TryParse(e.Args[wait + 1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid))
        {
            try
            {
                using var previous = System.Diagnostics.Process.GetProcessById(pid);
                previous.WaitForExit(60_000);
            }
            catch (ArgumentException)
            {
                // already gone
            }
        }

        // Only one instance: a second start brings the running window back (or asks it to quit) and ends.
        _instance = SingleInstance.TryAcquire(InstanceName);
        if (_instance is null || quit)
        {
            var exitCode = 0;
            if (_instance is null && quit)
            {
                exitCode = QuitRunningInstance() ? 0 : 1;
            }
            else if (_instance is null)
            {
                AllowSetForegroundWindow(AsfwAny); // let the running instance bring its window to the front
                SingleInstance.Signal(InstanceName, InstanceCommand.Show);
            }
            _instance?.Dispose();
            _instance = null;
            Shutdown(exitCode);
            return;
        }

        // UI language before the first text is shown: setting → Nextcloud account → Windows.
        var early = LocalSettings.Load(MedientaggerPaths.SettingsFile);
        L10n.Apply(L10n.Resolve(early.Language, early.AccountLanguage, L10n.Windows));

        // A move of the local data chosen on the setup page runs now - before the database or a log file is opened.
        string? moved = null;
        try
        {
            moved = AppLocations.CompletePendingMove(AppContext.BaseDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This process already resolved its paths (database, log, settings) to the new place - going on would open
            // an empty database there. Log where the pointer names the data now (the old place unless the database was
            // moved already), tell the user, end; the next start works with consistent paths.
            var stillPlanned = AppLocations.ReadPointer(AppContext.BaseDirectory)?["moveDataFrom"] is not null;
            var home = AppLocations.DataDirFor(AppContext.BaseDirectory);
            new AppLog(Path.Combine(home, "logs")).Error("Locations", "Moving the local data failed - the program ends" +
                (stillPlanned ? " (the rest follows at the next start)" : " (the data stays at the previous place)"), ex);
            AppDialog.Inform(null, DialogTone.Warning, Strings.App_MoveTitle,
                stillPlanned ? Strings.App_MoveIncomplete : Strings.App_MoveFailed);
            Shutdown();
            return;
        }
        if (moved is not null)
        {
            Log.Info("Locations", moved);
        }

        var removed = Log.Cleanup();
        Log.Info("App", $"Started (version {typeof(App).Assembly.GetName().Version}{(auto ? ", with Windows" : "")}, language {L10n.Current}, {Edition.Name} edition)" +
            (removed > 0 ? $"; {removed} old log file(s) deleted" : ""));
        OpenCatalog();

        _session = new AppSession(auto, Log);
        ApplySetupChoices(_session);
        _window = new MainWindow(_session, ResumeWizard(_session) || WizardAtStart(_session) ? "wizard" : null);
        _window.Closing += Window_Closing;
        MainWindow = _window;
        SessionEnding += (_, _) => _exiting = true; // Windows logoff/shutdown: really close
        _tray = new TrayIcon(ShowWindow, ExitApp);
        _session.LanguageChanged += () => Dispatcher.BeginInvoke(RebuildWindow); // after the caller (e.g. the setup page) is done
        _instance.Listen(
            () => Dispatcher.BeginInvoke(ShowWindow),
            () => Dispatcher.BeginInvoke(ExitApp));

        if (auto && _session.Settings.CloseToTray)
        {
            Log.Info("App", "Started with Windows - running in the notification area");
        }
        else
        {
            if (auto)
            {
                _window.WindowState = WindowState.Minimized; // started with Windows: stay out of the way
            }
            _window.Show();
        }
        _ = StartOllamaThenCheckUpdatesAsync(_window); // also when the window stays hidden
        _ = RefreshAccountLanguageAsync();
        _session.Background.Start(); // new photos / continuing the full run without a click (setup → "Neue Fotos")
    }

    /// <summary>
    /// The Setup.exe's page "Privacy": on a new installation the user chose whether the program looks
    /// for updates - taken over once, before the update check can start (it waits a minute after the start).
    /// </summary>
    internal static void ApplySetupChoices(AppSession session)
    {
        try
        {
            if (SetupChoices.Apply(AppContext.BaseDirectory, session.Settings, MedientaggerPaths.SettingsFile) is { } line)
            {
                session.Log.Info("App", line);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            session.Log.Warn("App", "Choice of the setup not saved (taken over at the next start): " + e.Message);
        }
    }

    /// <summary>The assistant was left for a restart (moving the local data from its step "AI &amp; hardware"): it opens
    /// again at that step, once.</summary>
    private static bool ResumeWizard(AppSession session)
    {
        if (SetupState.TakeResumeStep(session.Settings) is not { } step)
        {
            return false;
        }
        session.WizardStep = step;
        try
        {
            session.SaveSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("App", "Setting not saved (step of the setup assistant): " + e.Message);
        }
        Log.Info("App", $"The setup assistant continues at step {step + 1} (after a restart)");
        return true;
    }

    /// <summary>
    /// Opens the catalog once at startup, before anything else uses it: a schema change - and the copy of the catalog
    /// made before it - happens here and is logged, not in whichever page opens the catalog first.
    /// </summary>
    private static void OpenCatalog()
    {
        if (!File.Exists(MedientaggerPaths.Database))
        {
            return; // a new catalog needs no copy; it is created where it is first used
        }
        try
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            if (c.Backup is { } b)
            {
                Log.Info("Catalog", $"Schema changed from v{b.FromVersion} to v{Catalog.SchemaVersion}; the catalog as it was before is in {b.Path}" +
                    (b.Removed.Count > 0 ? $"; {b.Removed.Count} older copies removed (the last {Catalog.KeptBackups} stay)" : ""));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Log.Error("Catalog", "The catalog could not be opened", e);
        }
    }

    /// <summary>
    /// The setup assistant opens instead of the overview while account, token, folders or a sample are missing -
    /// unless the user has finished or closed it once (<see cref="SetupState.OpensAtStart"/>).
    /// </summary>
    private static bool WizardAtStart(AppSession session)
    {
        if (session.Settings.SetupDone)
        {
            return false;
        }
        var ctx = session.Context;
        var token = false;
        var sample = false;
        try
        {
            token = ctx is not null && session.Vault.Load(ctx.Account.Url) is not null;
        }
        catch (CredentialException e)
        {
            Log.Warn("App", "Token in the Windows vault not readable: " + e.Message);
        }
        try
        {
            using var c = Catalog.Open(MedientaggerPaths.Database);
            sample = c.HasTrial();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Warn("App", "Database not readable: " + e.Message);
        }
        var incomplete = SetupState.IsIncomplete(ctx is not null, token, ctx?.Config.SelectedFolders.Count > 0, sample);
        var open = SetupState.OpensAtStart(session.Settings, incomplete);
        if (open)
        {
            Log.Info("App", $"Setup incomplete (account {ctx is not null}, token {token}, folders {ctx?.Config.SelectedFolders.Count > 0}, sample {sample}) - the setup assistant opens");
        }
        return open;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_session is not null)
        {
            var ours = _session.Ollama?.StartedByUs == true;
            var bound = _session.Ollama?.Bind != false;
            _session.Dispose(); // stops an Ollama server only if this app started it and it is bound to the app
            Log.Info("App", !ours ? "Exited"
                : bound ? "Exited (the Ollama it started was stopped)"
                : "Exited (the Ollama it started keeps running - not bound to Media Tagger)");
        }
        _instance?.Dispose();
        base.OnExit(e);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_exiting && _session?.Settings.CloseToTray == true)
        {
            e.Cancel = true;
            _window!.Hide();
            Log.Info("App", "Window closed - keeps running in the notification area");
        }
    }

    private void ShowWindow()
    {
        if (_window is null || _exiting)
        {
            return;
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }
        _window.Activate();
    }

    /// <summary>
    /// The UI follows the Nextcloud account's language: asked once at start (the overview and the token check
    /// ask again). Silent when there is no token or the server cannot be reached - the last known language stays.
    /// </summary>
    private async Task RefreshAccountLanguageAsync()
    {
        if (_session?.Context is not { } ctx)
        {
            return;
        }
        try
        {
            if (_session.Vault.Load(ctx.Account.Url) is not { } token)
            {
                return;
            }
            using var client = new ServerClient(ctx.Account.Url, token, retries: 0);
            var me = await client.WhoAmIAsync(); // continues on the UI thread
            if (me.ReportsLanguage)
            {
                _session.NoteAccountLanguage(me.Language);
            }
            await _session.NoteDevicesAsync(client, me); // names this PC on the server, notes the account's other PCs
        }
        catch (Exception e) when (e is ServerApiException or HttpRequestException or TaskCanceledException or CredentialException)
        {
            Log.Info("App", "Account language not checked: " + e.Message);
        }
    }

    /// <summary>
    /// A language change applies at once: the window is built again in the new language at the same
    /// place, showing the same page; the process, a running analysis and the notification-area icon stay.
    /// </summary>
    private void RebuildWindow()
    {
        if (_window is null || _session is null || _exiting)
        {
            return;
        }
        var old = _window;
        var fresh = new MainWindow(_session, old.CurrentTarget) { WindowStartupLocation = WindowStartupLocation.Manual };
        var bounds = old.WindowState == WindowState.Normal ? new Rect(old.Left, old.Top, old.Width, old.Height) : old.RestoreBounds;
        if (!bounds.IsEmpty)
        {
            (fresh.Left, fresh.Top, fresh.Width, fresh.Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
        }
        fresh.WindowState = old.WindowState;
        fresh.Closing += Window_Closing;
        _window = fresh;
        MainWindow = fresh; // before closing the old one (ShutdownMode=OnMainWindowClose)
        old.Closing -= Window_Closing;
        old.Detach();
        if (old.IsVisible)
        {
            fresh.Show();
            fresh.Activate();
        }
        old.Close();
        _tray?.UpdateTexts();
        Log.Info("App", $"Window rebuilt in language {L10n.Current}");
    }

    /// <summary>
    /// Ollama first (the update check compares its version), then - a minute later, so it never slows the start - the
    /// weekly update check.
    /// </summary>
    private async Task StartOllamaThenCheckUpdatesAsync(MainWindow window)
    {
        await window.StartOllamaAsync();
        if (_session is null)
        {
            return;
        }
        await Task.Delay(TimeSpan.FromMinutes(1));
        if (_session is { } session)
        {
            await new UpdateChecker(session).CheckIfDueAsync();
        }
    }

    /// <summary>Command-line switch: wait for the given process to end before starting (restart after a data move).</summary>
    public const string WaitForArgument = "--wait-for";

    /// <summary>How long a running instance gets to end after "quit" (it stops a run and an Ollama it started).</summary>
    public static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// "--quit": asks the running instance of this Windows session to quit and waits until its process has really ended
    /// - the installer replaces the program files right after, and tests start the next instance. False if it still runs
    /// after <see cref="QuitTimeout"/> (exit code 1).
    /// </summary>
    private static bool QuitRunningInstance()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var others = System.Diagnostics.Process.GetProcessesByName(self.ProcessName)
            .Where(p => p.Id != self.Id && p.SessionId == self.SessionId).ToList();
        try
        {
            SingleInstance.Signal(InstanceName, InstanceCommand.Quit);
            return SingleInstance.WaitForExit(others, QuitTimeout);
        }
        finally
        {
            others.ForEach(p => p.Dispose());
        }
    }

    /// <summary>
    /// "--uninstall [--delete-data]": ends a running instance, removes this program's autostart
    /// entry and - only if the user said so in the uninstaller - the local data and the stored token (see
    /// <see cref="Uninstall"/>). Exit code 0 = done, 1 = the running instance did not end (nothing removed),
    /// 2 = something could not be removed (logged).
    /// </summary>
    private static int RunUninstall(bool deleteData)
    {
        if (!QuitRunningInstance())
        {
            Log.Warn("Uninstall", "The running instance did not end - the program removed nothing");
            return 1;
        }
        var autostart = Environment.ProcessPath is { } exe && Uninstall.RemoveAutostart(new CurrentUserRunKey(), exe);
        if (!deleteData)
        {
            Log.Info("Uninstall", $"Program removed by the uninstaller{(autostart ? ", autostart entry removed" : "")}; local data kept in {MedientaggerPaths.LocalHome}");
            return 0;
        }
        IReadOnlyList<NextcloudAccount> accounts = [];
        try
        {
            accounts = SyncFolders.Parse(MedientaggerPaths.NextcloudCfg);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // no Nextcloud client config: no sync folders to protect, no account whose token could be stored
        }
        var result = Uninstall.DeleteLocalData(AppLocations.Resolve(AppContext.BaseDirectory), accounts.SelectMany(a => a.Folders).Select(f => f.Local));
        string? tokenError = null;
        try
        {
            // without any account in the client configuration: every token of this program
            Uninstall.DeleteTokens(new TokenVault(new WindowsCredentialStore()), accounts.Select(a => a.Url));
        }
        catch (Exception ex) when (ex is CredentialException or System.ComponentModel.Win32Exception)
        {
            tokenError = ex.Message;
        }
        if (result.Complete && tokenError is null)
        {
            return 0; // nothing logged: the log folder is gone with the rest
        }
        Log.Warn("Uninstall", "Removing the local data was incomplete: " + (result.Refused ?? string.Join("; ", result.Failed)) +
            (tokenError is null ? "" : "; stored token: " + tokenError));
        return 2;
    }

    /// <summary>
    /// Ends this instance regularly (Ollama is stopped as usual) and starts a new one that waits until this one is gone -
    /// e.g. to move the local data before anything opens the database.
    /// </summary>
    public static void Restart()
    {
        if (Environment.ProcessPath is { } exe)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            psi.ArgumentList.Add(WaitForArgument);
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            System.Diagnostics.Process.Start(psi)?.Dispose();
        }
        ((App)Current).ExitApp();
    }

    private void ExitApp()
    {
        _exiting = true;
        if (_window is not null)
        {
            _window.Close(); // ShutdownMode=OnMainWindowClose -> OnExit
        }
        else
        {
            Shutdown();
        }
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("App", "Unexpected error", e.Exception);
        // Only the exception type and message are shown - our exceptions never contain the token.
        var text = L10n.Format(Strings.App_ErrorText, e.Exception.GetType().Name, e.Exception.Message);
        e.Handled = true;
        try
        {
            AppDialog.Inform(null, DialogTone.Error, Strings.App_ErrorTitle, text);
        }
        catch (Exception dialogError) when (dialogError is InvalidOperationException or System.Windows.Markup.XamlParseException or ResourceReferenceKeyNotFoundException)
        {
            // the app's own dialog cannot be built (the error may come from there): the plain Windows message box
            Log.Error("App", "Error dialog failed", dialogError);
            MessageBox.Show(text, Strings.App_ErrorTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}

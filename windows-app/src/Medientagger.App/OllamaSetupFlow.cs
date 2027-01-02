using System.Windows;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>How a page shows the progress of <see cref="OllamaSetupFlow"/>.</summary>
public interface IInstallView
{
    void Status(string text);

    /// <summary>0..1, or null = no bar.</summary>
    void Progress(double? value);

    /// <summary>Whether the user can still cancel (only while downloading).</summary>
    void Cancellable(bool possible);
}

/// <summary>
/// Installs or updates Ollama after a question (setup assistant: "Ollama installieren", setup page: "Ollama
/// aktualisieren"). Runs, uploads and model downloads wait meanwhile (one reservation): Ollama's
/// installer ends every running Ollama. Afterwards the Medientagger connects to Ollama again; after an update over its
/// own server it ends what the installer started and starts its own again (<see cref="AfterInstallAsync"/>).
/// </summary>
public sealed class OllamaSetupFlow(AppSession session)
{
    /// <summary>Returns true when Ollama was installed.</summary>
    public async Task<bool> RunAsync(Window? owner, IInstallView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        using var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_OllamaInstall)));
        if (reservation is null)
        {
            view.Status(session.Runs.Reserved is { } other ? L10n.Format(Strings.Common_PleaseWait, other.Ui) : Strings.Settings_NotWhileRunning);
            return false;
        }
        using var http = Releases.CreateClient(AppVersion.Current, TimeSpan.FromSeconds(30));
        var installer = new OllamaInstaller(http);
        Release release;
        view.Status(Strings.Ollama_Looking);
        try
        {
            release = await installer.LatestAsync(ct);
        }
        catch (Exception e) when (e is ReleaseException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            view.Status(Strings.Ollama_Failed);
            session.Log.Error("Ollama", "Newest Ollama release not readable", e);
            return false;
        }
        if (release.Asset is not { } asset)
        {
            view.Status(Strings.Ollama_Failed);
            session.Log.Error("Ollama", $"Ollama {release.Tag}: the release has no {OllamaInstaller.AssetName} with a checksum - nothing installed");
            return false;
        }
        var installed = await InstalledVersionAsync();
        var size = L10n.Format(Strings.Common_Gb, asset.Size / (double)HardwareCheck.GiB);
        var question = installed is null
            ? L10n.Format(Strings.Ollama_InstallQuestion, release.Version.ToString(3), size)
            : L10n.Format(Strings.Ollama_UpdateQuestion, release.Version.ToString(3), size, installed.ToString(3));
        // "What's new?" only for an update; a first installation has nothing to compare with
        var whatsNew = installed is null ? null : new DialogLink(Strings.Setup_WhatsNew, Updates.ReleasePage(Updates.OllamaProduct, release.Version));
        if (!AppDialog.Confirm(owner, DialogTone.Question, installed is null ? Strings.Ollama_InstallTitle : Strings.Ollama_UpdateTitle, question, installed is null ? Strings.Dialog_Install : Strings.Dialog_Update, whatsNew))
        {
            view.Status(Strings.Ollama_Nothing);
            session.Log.Info("Ollama", $"Install of Ollama {release.Version.ToString(3)}: not confirmed (user)");
            return false;
        }
        session.Log.Info("Ollama", $"Install of Ollama {release.Version.ToString(3)} started (installed: {installed?.ToString(3) ?? "none"}): download {asset.Url} ({asset.Size} bytes, sha256 {asset.Sha256})");
        var version = release.Version.ToString(3);
        var ownServerBefore = false;
        var since = DateTime.MaxValue;
        view.Cancellable(true);
        view.Progress(0);
        var progress = new Progress<(long Done, long Total)>(p => // created on the UI thread: reports arrive there
        {
            view.Status(L10n.Format(Strings.Ollama_Downloading, version, L10n.Format(Strings.Wizard_DownloadPercent, (double)p.Done / p.Total, size)));
            view.Progress((double)p.Done / p.Total);
        });
        try
        {
            await installer.InstallAsync(release, progress, () =>
            {
                session.Log.Info("Ollama", $"Checksum, signature ({OllamaInstaller.Publisher}) and version checked - installer runs: {string.Join(' ', OllamaInstaller.SilentArguments)}");
                since = DateTime.Now; // what starts from now on in Ollama's folder is the installer's
                ownServerBefore = session.Ollama?.StopOwnServer() == true; // the installer ends it anyway; ours goes cleanly
                Application.Current.Dispatcher.Invoke(() =>
                {
                    view.Cancellable(false);
                    view.Progress(null);
                    view.Status(L10n.Format(Strings.Ollama_Installing, version));
                });
            }, installed, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            view.Status(Strings.Ollama_Cancelled);
            session.Log.Info("Ollama", "Install of Ollama cancelled (user)");
            return false;
        }
        catch (Exception e) when (e is ReleaseException or HttpRequestException or IOException or UnauthorizedAccessException
                                      or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            view.Status(Strings.Ollama_Failed);
            session.Log.Error("Ollama", $"Install of Ollama {version} stopped", e);
            return false;
        }
        finally
        {
            view.Cancellable(false);
            view.Progress(null);
        }
        session.Log.Info("Ollama", $"Ollama {version} installed");
        await AfterInstallAsync(session, ownServerBefore, since);
        view.Status(L10n.Format(Strings.Ollama_Installed, version));
        session.NoteOllamaChanged();
        return true;
    }

    /// <summary>
    /// After Ollama's installer: connects to Ollama again. The installer ended every Ollama and started Ollama's own app,
    /// whose server usually answers a moment later. <paramref name="ownServerBefore"/>: our own server ran before (and
    /// ended with the installer); then the state from before comes back (finding of the user: the
    /// Ollama instance kept running after Media Tagger was closed) - what the installer started since
    /// <paramref name="since"/> is ended and we start our own again: bound as set, with the chosen models folder and
    /// without the prompt cache. Otherwise (Ollama's own app ran before) it stays as Ollama's installer sets it up.
    /// </summary>
    internal static async Task AfterInstallAsync(AppSession session, bool ownServerBefore, DateTime since)
    {
        if (session.Ollama is not { } launcher)
        {
            return;
        }
        if (ownServerBefore && session.FindOllama() is { } exe)
        {
            var ended = await launcher.EndInstallerStartedAsync(exe, since, CancellationToken.None);
            session.Log.Info("Ollama", ended.Count == 0
                ? "After the installation: Ollama's installer started nothing that is still running"
                : $"After the installation: ended what Ollama's installer started ({string.Join(", ", ended.Select(p => $"{p.Name} {p.Id}"))}) - Media Tagger starts its own Ollama again, as before the update");
            await session.EnsureOllamaAsync(beforeRun: false);
            if (session.OllamaState == OllamaStart.AlreadyRunning)
            {
                session.Log.Warn("Ollama", "After the installation another Ollama still answers - it is not Media Tagger's and keeps running after it ends");
            }
        }
        else
        {
            session.OllamaState = await launcher.EnsureRunningAsync(session.FindOllama(), CancellationToken.None);
        }
        session.Log.Info("Ollama", "After the installation: " + session.OllamaState);
    }

    /// <summary>The running Ollama's version (null: none answers).</summary>
    public async Task<Version?> InstalledVersionAsync()
    {
        if (session.Context is not { } ctx)
        {
            return null;
        }
        try
        {
            using var ollama = new OllamaClient(ctx.Config.Ollama.Host);
            return await ollama.VersionAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

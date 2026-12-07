using System.Diagnostics;
using System.Windows;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>
/// The update check of the app: at most weekly on its own (setting on the setup page, default on),
/// or by hand; findings go to <see cref="AppSession.UpdateFindings"/> (overview banner, setup page). Installing a newer
/// Medientagger downloads its Setup.exe, checks the published checksum and starts it with its pages - it ends this
/// program itself. Ollama is updated through <see cref="OllamaSetupFlow"/>.
/// </summary>
public sealed class UpdateChecker(AppSession session)
{
    /// <summary>On start: checks when switched on and due; never while a run goes (it waits for the next start).</summary>
    public async Task CheckIfDueAsync()
    {
        _ = Updates.CleanDownloads(DateTime.UtcNow);
        if (!session.Settings.UpdateCheck || !Updates.Due(session.Settings.LastUpdateCheck, DateTimeOffset.UtcNow) || session.Runs.IsBusy)
        {
            return;
        }
        await CheckNowAsync(CancellationToken.None);
    }

    public async Task<UpdateResult> CheckNowAsync(CancellationToken ct)
    {
        using var http = Releases.CreateClient(AppVersion.Current, TimeSpan.FromSeconds(30));
        var ollama = new OllamaSetupFlow(session);
        var feed = Updates.MedientaggerFeedUri;
        var result = await Updates.CheckAsync(http, AppVersion.Current, _ => ollama.InstalledVersionAsync(), feed, OllamaInstaller.Feed, ct);
        foreach (var f in result.Found)
        {
            session.Log.Info("Updates", $"{f.Product} {f.Latest.Version.ToString(3)} is available (installed: {f.Installed.ToString(3)})");
        }
        foreach (var e in result.Errors)
        {
            session.Log.Warn("Updates", "Check failed: " + e);
        }
        if (result.Found.Count == 0 && result.Errors.Count == 0)
        {
            var note = feed is null ? ", no release feed" : result.NoMedientaggerRelease ? ", no published release yet" : "";
            session.Log.Info("Updates", $"Up to date (Media Tagger {AppVersion.Text}{note})");
        }
        if (result.Errors.Count == 0)
        {
            session.Settings.LastUpdateCheck = DateTimeOffset.UtcNow; // a failed check is repeated at the next start
            try
            {
                session.SaveSettings();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                session.Log.Warn("Updates", "Time of the check not saved: " + e.Message);
            }
        }
        session.SetUpdateFindings(result);
        return result;
    }

    /// <summary>Downloads and checks the newer Setup.exe and starts it (after a question); true when it was started.</summary>
    public async Task<bool> InstallMedientaggerAsync(Window? owner, UpdateFound update, IInstallView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(view);
        if (update.Latest.Asset is not { } asset)
        {
            view.Status(Strings.Update_Failed);
            session.Log.Error("Updates", $"Media Tagger {update.Latest.Tag}: the release has no Setup.exe with a checksum - nothing installed");
            return false;
        }
        if (session.Runs.IsBusy)
        {
            view.Status(session.Runs.Reserved is { } other ? L10n.Format(Strings.Common_PleaseWait, other.Ui) : Strings.Settings_NotWhileRunning);
            return false;
        }
        var version = update.Latest.Version.ToString(3);
        var size = L10n.Format(Strings.Common_Mb, asset.Size / (1024.0 * 1024.0));
        if (!AppDialog.Confirm(owner, DialogTone.Question, Strings.Update_Title, L10n.Format(Strings.Update_Question, version, size, AppVersion.Text),
                Strings.Dialog_Install))
        {
            view.Status(Strings.Ollama_Nothing);
            session.Log.Info("Updates", $"Update to Media Tagger {version}: not confirmed (user)");
            return false;
        }
        session.Log.Info("Updates", $"Update to Media Tagger {version}: download {asset.Url} ({asset.Size} bytes, sha256 {asset.Sha256})");
        view.Cancellable(true);
        view.Progress(0);
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            view.Status(L10n.Format(Strings.Update_Downloading, version, L10n.Format(Strings.Wizard_DownloadPercent, (double)p.Done / p.Total, size)));
            view.Progress((double)p.Done / p.Total);
        });
        HeldFile held;
        try
        {
            using var http = Releases.CreateClient(AppVersion.Current, TimeSpan.FromSeconds(30));
            held = await Updates.DownloadMedientaggerSetupAsync(http, update.Latest, progress, p => Updates.SetupTrusted(p, update.Latest.Version), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            view.Status(Strings.Ollama_Cancelled);
            session.Log.Info("Updates", "Update download cancelled (user)");
            return false;
        }
        catch (Exception e) when (e is ReleaseException or HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            view.Status(Strings.Update_Failed);
            session.Log.Error("Updates", $"Update to Media Tagger {version} stopped", e);
            return false;
        }
        finally
        {
            view.Cancellable(false);
            view.Progress(null);
        }
        var setup = held.Path;
        try
        {
            // with its pages: the user sees what it does; it ends this program itself ("--quit") before copying. Held
            // until it runs: the checked file is the one that starts.
            Process.Start(new ProcessStartInfo(setup) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(setup)! })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            view.Status(Strings.Update_Failed);
            session.Log.Error("Updates", "Setup.exe not started", e);
            return false;
        }
        finally
        {
            held.Dispose();
        }
        session.Log.Info("Updates", $"Checksum checked - Setup.exe of Media Tagger {version} started: {setup}");
        view.Status(L10n.Format(Strings.Update_Started, version));
        return true;
    }
}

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
    /// <summary>
    /// On start: checks when switched on and due - or while the last check found an update that is not installed yet or
    /// could not read a feed (<see cref="Updates.CheckAtStart"/>); never while a run goes (it waits for the next start).
    /// </summary>
    public async Task CheckIfDueAsync()
    {
        _ = Updates.CleanDownloads(DateTime.UtcNow);
        if (!Updates.CheckAtStart(session.Settings.UpdateCheck, session.Runs.IsBusy, session.Settings.LastUpdateCheck, DateTimeOffset.UtcNow,
                StoredUpdateStatus.Read(session.Settings.LastUpdateStatus), AppVersion.Current))
        {
            return;
        }
        await CheckNowAsync(CancellationToken.None);
    }

    public async Task<UpdateResult> CheckNowAsync(CancellationToken ct)
    {
        using var http = Releases.CreateClient(AppVersion.Current, TimeSpan.FromSeconds(30));
        var ollama = new OllamaSetupFlow(session);
        var result = await Updates.CheckAsync(http, AppVersion.Current, _ => ollama.InstalledVersionAsync(), Updates.MedientaggerFeedUri, OllamaInstaller.Feed, ct);
        foreach (var (warning, text) in LogLines(result, AppVersion.Current))
        {
            if (warning)
            {
                session.Log.Warn("Updates", text);
            }
            else
            {
                session.Log.Info("Updates", text);
            }
        }
        if (result.Errors.Count == 0)
        {
            session.Settings.LastUpdateCheck = DateTimeOffset.UtcNow; // a failed check is repeated at the next start
        }
        session.Settings.LastUpdateStatus = StoredUpdateStatus.From(result.Statuses ?? []);
        try
        {
            session.SaveSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            session.Log.Warn("Updates", "Result of the check not saved: " + e.Message);
        }
        session.SetUpdateFindings(result);
        return result;
    }

    /// <summary>One log line per program (English, like the whole log); a failed feed as a warning.</summary>
    internal static IEnumerable<(bool Warning, string Text)> LogLines(UpdateResult result, Version program)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var s in result.Statuses ?? [])
        {
            var latest = s.Latest?.ToString(3);
            switch (s.State)
            {
                case UpdateState.Newer when result.Found.FirstOrDefault(f => f.Product == s.Product) is { } f:
                    yield return (false, $"{f.Product} {f.Latest.Version.ToString(3)} is available (installed: {f.Installed.ToString(3)})");
                    break;
                case UpdateState.UpToDate:
                    yield return (false, s.Product == Updates.MedientaggerProduct
                        ? $"{s.Product} {program.ToString(3)} is up to date (newest release: {latest})"
                        : $"{s.Product} is up to date (newest release: {latest})");
                    break;
                case UpdateState.NoRelease:
                    yield return (false, $"{s.Product} {program.ToString(3)} is up to date (no published release yet)");
                    break;
                case UpdateState.NotChecked:
                    yield return (false, s.Product == Updates.OllamaProduct ? "Ollama not checked: not running" : $"{s.Product} not checked: no release feed");
                    break;
                case UpdateState.Failed:
                    foreach (var e in result.Errors.Where(e => e.StartsWith(s.Product + ":", StringComparison.Ordinal)))
                    {
                        yield return (true, "Check failed: " + e);
                    }
                    break;
            }
        }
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
                Strings.Dialog_Install, new DialogLink(Strings.Setup_WhatsNew, Updates.ReleasePage(Updates.MedientaggerProduct, update.Latest.Version))))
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
            // with its pages, never silent (Updates.SetupStartInfo); it ends this program itself ("--quit") before
            // copying. Held until it runs: the checked file is the one that starts.
            Process.Start(Updates.SetupStartInfo(setup))?.Dispose();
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

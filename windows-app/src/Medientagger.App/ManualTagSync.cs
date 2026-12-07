using Medientagger.Core;

namespace Medientagger.App;

/// <summary>
/// Puts the user's manual tags that are not on the server yet up:
/// from the "Dateien" page when it opens and after a new tag, and from the background check (every minute; while tags
/// stay pending at most every <see cref="RetryEvery"/>). Independent of the release of the trial (that is about AI tags)
/// and of the "Neue Fotos" mode. An unreachable server is logged once per streak, not every few minutes. UI thread.
/// Also the other way: AI tags the user marked wrong in a file checked in the review view's option "all
/// analysed files" come off the server (<see cref="Catalog.PendingWrongUploads"/>) - removing needs no release either.
/// </summary>
public sealed class ManualTagSync(AppSession session)
{
    /// <summary>How long to wait before trying again while tags stay pending (server not reachable, file not synced).</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(10);

    private bool _running;
    private bool _failing;
    private DateTime _next = DateTime.MinValue;

    /// <summary>Tags still waiting after the last attempt (null = not known yet).</summary>
    public int? Pending { get; private set; }

    /// <summary>
    /// AI tags marked wrong in a checked file (review view, "all analysed files") still on the server after the last
    /// attempt (null = not known yet).
    /// </summary>
    public int? PendingRemovals { get; private set; }

    /// <summary>Raised after every attempt (the "Dateien" page shows <see cref="Pending"/>).</summary>
    public event Action? Changed;

    /// <summary>Background check: only when due.</summary>
    public Task TickAsync() => DateTime.Now < _next ? Task.CompletedTask : RunAsync();

    /// <summary>Uploads what is pending now (no-op while another attempt runs).</summary>
    public async Task RunAsync()
    {
        var ctx = session.Context;
        if (_running || ctx is null)
        {
            return;
        }
        _running = true;
        try
        {
            var (count, removals) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return (c.PendingManualCount(), c.PendingWrongCount());
            });
            string? token = null;
            if (count + removals > 0)
            {
                try
                {
                    token = session.Vault.Load(ctx.Account.Url);
                }
                catch (CredentialException)
                {
                    token = null;
                }
            }
            if (count + removals == 0 || token is null || ServerClient.WasRejected(token))
            {
                (Pending, PendingRemovals) = (count, removals);
                _next = count + removals == 0 ? DateTime.MinValue : DateTime.Now + RetryEvery;
                return;
            }
            var s = await Task.Run(async () =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                using var client = new ServerClient(ctx.Account.Url, token);
                return await new ManualTags(c, client).SyncPendingAsync(DateTimeOffset.UtcNow);
            });
            if (s.Uploaded > 0)
            {
                session.Log.Info("Upload", $"Manual tags: {s.Uploaded} uploaded" +
                    (s.StillPending > 0 ? $", {s.StillPending} still waiting (file not on the server yet)" : ""));
            }
            if (s.Removed > 0)
            {
                session.Log.Info("Upload", $"AI tags marked wrong in checked files: {s.Removed} removed from the server" +
                    (s.RemovalsPending > 0 ? $", {s.RemovalsPending} still waiting" : ""));
            }
            _failing = false;
            (Pending, PendingRemovals) = (s.StillPending, s.RemovalsPending);
            _next = s.StillPending + s.RemovalsPending == 0 ? DateTime.MinValue : DateTime.Now + RetryEvery;
        }
        catch (Exception e) when (ManualTags.IsServerFailure(e) || e is Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            if (!_failing)
            {
                session.Log.Warn("Upload", $"Manual tags not uploaded (tried again automatically): {e.Message}");
            }
            _failing = true;
            _next = DateTime.Now + RetryEvery;
        }
        finally
        {
            _running = false;
            Changed?.Invoke();
        }
    }
}

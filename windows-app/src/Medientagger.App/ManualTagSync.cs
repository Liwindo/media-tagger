using Medientagger.Core;

namespace Medientagger.App;

/// <summary>
/// Puts the user's manual tags that are not on the server yet up:
/// from the "Dateien" page when it opens and after a new tag, and from the background check (every minute; while tags
/// stay pending at most every <see cref="RetryEvery"/>). Independent of the release of the trial (that is about AI tags)
/// and of the "Neue Fotos" mode. An unreachable server is logged once per streak, not every few minutes. UI thread.
/// Also the other way: AI tags and sentences the user marked wrong in a file checked in the review view's option "all
/// analysed files" come off the server (<see cref="Catalog.PendingWrongUploads"/>, <see cref="Catalog.PendingWrongDescriptions"/>)
/// - removing needs no release either. With the descriptions on, the user's own sentences go up and taken back ones come
/// off (<see cref="ManualTags.SendOwnDescriptions"/>).
/// </summary>
public sealed class ManualTagSync(AppSession session)
{
    /// <summary>How long to wait before trying again while tags stay pending (server not reachable, file not synced).</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(10);

    private bool _running;
    private bool _failing;
    private DateTime _next = DateTime.MinValue;

    /// <summary>Tags and own sentences still waiting after the last attempt (null = not known yet).</summary>
    public int? Pending { get; private set; }

    /// <summary>At the last attempt the own sentences waited for a server app that tells them from the models' (1.0.0+).</summary>
    public bool OwnDescriptionsNeedServerApp { get; private set; }

    /// <summary>
    /// AI tags and sentences marked wrong in a checked file (review view, "all analysed files"), and the sentences and
    /// texts a switch set to "remove", still on the server after the last attempt (null = not known yet).
    /// </summary>
    public int? PendingRemovals { get; private set; }

    /// <summary>An attempt is in progress.</summary>
    internal bool Running => _running;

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
            // a switch set to "remove" (descriptions or image texts): this app's own ones go off the server
            var removeDescriptions = ctx.Config.Analysis.Descriptions == ContentSwitch.Remove;
            var removeTexts = ctx.Config.Analysis.ImageTexts == ContentSwitch.Remove;
            var sendOwn = ctx.DescriptionVersion is not null; // own sentences wait while the descriptions are off
            var (count, removals) = await Task.Run(() =>
            {
                using var c = Catalog.Open(MedientaggerPaths.Database);
                return (c.PendingManualCount() + (sendOwn ? c.PendingOwnDescriptionCount() : 0), c.PendingWrongCount() + c.PendingWrongDescriptionCount()
                    + ManualTags.PendingClears(c, removeDescriptions, removeTexts));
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
                return await new ManualTags(c, client) { RemoveDescriptions = removeDescriptions, RemoveTexts = removeTexts, SendOwnDescriptions = sendOwn }
                    .SyncPendingAsync(DateTimeOffset.UtcNow);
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
            if (s.DescriptionsRemoved > 0)
            {
                session.Log.Info("Upload", $"Descriptions marked wrong in checked files: {s.DescriptionsRemoved} removed from the server" +
                    (s.DescriptionRemovalsPending > 0 ? $", {s.DescriptionRemovalsPending} still waiting" : ""));
            }
            if (s.DescriptionsCleared + s.TextsCleared > 0)
            {
                session.Log.Info("Upload", $"Switched off with removal: {s.DescriptionsCleared} descriptions and {s.TextsCleared} image texts " +
                    "removed from the server" + (s.ClearsPending > 0 ? $", {s.ClearsPending} still waiting" : ""));
            }
            if (s.OwnDescriptions > 0)
            {
                session.Log.Info("Upload", $"Own descriptions: {s.OwnDescriptions} stored or removed on the server" +
                    (s.OwnDescriptionsPending > 0 ? $", {s.OwnDescriptionsPending} still waiting" : ""));
            }
            _failing = false;
            var removalsLeft = s.RemovalsPending + s.DescriptionRemovalsPending + s.ClearsPending;
            var left = s.StillPending + s.OwnDescriptionsPending;
            OwnDescriptionsNeedServerApp = s.OwnDescriptionsNeedServerApp;
            (Pending, PendingRemovals) = (left, removalsLeft);
            _next = left + removalsLeft == 0 ? DateTime.MinValue : DateTime.Now + RetryEvery;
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

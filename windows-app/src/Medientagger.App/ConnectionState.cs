using System.Text.Json;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>How a connection stands in the side bar: works (green), not known yet (yellow), needs the user (red).</summary>
public enum ConnectionTone
{
    Ok,
    Checking,
    Failed,
}

/// <summary>
/// A line of the side bar: its tone, the short text beside the dot, what else there is to say (tooltip and screen
/// readers; empty: nothing more) and where a click leads (a navigation target; empty: the card of the connection).
/// </summary>
public sealed record ConnectionStatus(ConnectionTone Tone, string Text, string Detail = "", string Target = "");

/// <summary>What the last question to the server found.</summary>
internal enum ServerAnswer
{
    Connected,
    Rejected,
    Unreachable,
}

/// <summary>
/// The two connections the app needs, shared by the side bar of every window: the Nextcloud server (whoami with the
/// stored token) and the local Ollama (the state of its last check, then its installed models). The server is asked at
/// most every <see cref="ServerInterval"/> unless a caller asks for it; each answer names this PC on the server and takes
/// the account's PCs and language (<see cref="AppSession.NoteDevicesAsync"/>, <see cref="AppSession.NoteAccountLanguage"/>).
/// Ollama runs on this PC and is asked on every check. Checks that overlap share one. UI thread.
/// </summary>
public sealed class ConnectionState(AppSession session)
{
    /// <summary>How long an answer of the server counts.</summary>
    internal static readonly TimeSpan ServerInterval = TimeSpan.FromMinutes(5);

    /// <summary>How long Ollama may take to list its models.</summary>
    private static readonly TimeSpan OllamaTimeout = TimeSpan.FromSeconds(10);

    private Task? _check;

    /// <summary>Set by <see cref="End"/>: checks still waiting end without a log line, no new one starts.</summary>
    private bool _ended;

    /// <summary>Cancels the checks still waiting (the token sources stay local: CA1001).</summary>
    private Action? _cancel;

    /// <summary>The last question to the server: when, for which account and token, what it found.</summary>
    private (DateTime At, int Key, ServerAnswer Answer, string AppVersion)? _asked;

    public ConnectionStatus Server { get; private set; } = new(ConnectionTone.Checking, Strings.Side_NextcloudChecking);

    public ConnectionStatus Ollama { get; private set; } = new(ConnectionTone.Checking, Strings.Side_OllamaChecking);

    /// <summary>Raised on the UI thread when <see cref="Server"/> or <see cref="Ollama"/> changed.</summary>
    public event Action? Changed;

    /// <summary>The clock of <see cref="ServerInterval"/> (tests: their own).</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>How often the server was asked in this session.</summary>
    internal int ServerQuestions { get; private set; }

    /// <summary>
    /// Checks both connections; <paramref name="askServer"/>: asks the server even if its last answer still counts (a check
    /// already going is followed by one more).
    /// </summary>
    public Task RefreshAsync(bool askServer = false)
    {
        if (_check is { IsCompleted: false } going)
        {
            return askServer ? _check = AgainAsync(going) : going;
        }
        return _check = CheckAsync(askServer);
    }

    private async Task AgainAsync(Task going)
    {
        await going;
        await CheckAsync(askServer: true);
    }

    /// <summary>The token check of the settings asked the server itself: its answer counts like one of these checks.</summary>
    public void NoteServer(Uri url, string token, string appVersion)
    {
        _asked = (Now(), Key(url, token), ServerAnswer.Connected, appVersion);
        SetServer(ServerStatus(ServerAnswer.Connected, appVersion));
    }

    /// <summary>The session ends (the app quits): the checks still waiting end at once, without a log line.</summary>
    internal void End()
    {
        _ended = true;
        _cancel?.Invoke();
    }

    private async Task CheckAsync(bool askServer)
    {
        if (_ended)
        {
            return;
        }
        var ctx = session.Context;
        await Task.WhenAll(CheckOllamaAsync(ctx), CheckServerAsync(ctx, askServer));
    }

    private async Task CheckServerAsync(AppContextInfo? ctx, bool askServer)
    {
        if (ctx is null)
        {
            // no account in the Nextcloud client, or settings that cannot be read (the details are in the log)
            SetServer(session.NoAccount ? new(ConnectionTone.Failed, Strings.Side_NextcloudNoAccount, Strings.Session_NoAccount)
                : new(ConnectionTone.Failed, Strings.Side_ConfigInvalid, Strings.Session_ConfigInvalid, "diagnostics"));
            return;
        }
        string? token = null;
        try
        {
            token = session.Vault.Load(ctx.Account.Url);
        }
        catch (CredentialException e)
        {
            session.Log.Error("Connections", "Stored token not readable", e); // shown as "no token"
        }
        if (token is null)
        {
            SetServer(new(ConnectionTone.Failed, Strings.Side_NextcloudNoToken, Target: TokenCard));
            return;
        }
        var key = Key(ctx.Account.Url, token);
        if (askServer || _asked is not { } last || last.Key != key || Now() - last.At > ServerInterval)
        {
            ServerQuestions++;
            using var cts = new CancellationTokenSource();
            _cancel += cts.Cancel;
            try
            {
                using var client = session.NewServerClient(ctx.Account.Url, token);
                var me = await client.WhoAmIAsync(cts.Token);
                _asked = (Now(), key, ServerAnswer.Connected, me.AppVersion);
                await session.NoteDevicesAsync(client, me, cts.Token);
                if (me.ReportsLanguage)
                {
                    session.NoteAccountLanguage(me.Language); // may rebuild the window in the account's language
                }
            }
            catch (ServerAuthException)
            {
                session.Log.Warn("Connections", "Nextcloud server rejected the stored token");
                _asked = (Now(), key, ServerAnswer.Rejected, "");
            }
            catch (Exception e) when (e is ServerApiException or HttpRequestException or OperationCanceledException)
            {
                if (_ended)
                {
                    return;
                }
                session.Log.Warn("Connections", $"Nextcloud server not reachable: {e.Message}");
                _asked = (Now(), key, ServerAnswer.Unreachable, "");
            }
            finally
            {
                _cancel -= cts.Cancel;
            }
        }
        SetServer(ServerStatus(_asked!.Value.Answer, _asked.Value.AppVersion));
    }

    private async Task CheckOllamaAsync(AppContextInfo? ctx)
    {
        var state = session.OllamaState;
        IReadOnlyList<string> missing = [];
        var answered = true;
        if (state is OllamaStart.AlreadyRunning or OllamaStart.Started && ctx is not null)
        {
            using var cts = new CancellationTokenSource(OllamaTimeout);
            _cancel += cts.Cancel;
            try
            {
                var models = await session.ReadInstalledModels(ctx.Config.Ollama.Host, cts.Token);
                missing = [.. new[] { ctx.Config.Ollama.ProposeModel, ctx.Config.Ollama.VerifyModel }.Distinct(StringComparer.Ordinal)
                    .Where(m => !models.Contains(m, StringComparer.Ordinal))];
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (_ended)
                {
                    return;
                }
                if (Ollama.Text != Strings.Side_OllamaNoAnswer)
                {
                    session.Log.Warn("Connections", $"Ollama does not answer: {e.Message}"); // once, not at every page
                }
                answered = false;
            }
            finally
            {
                _cancel -= cts.Cancel;
            }
        }
        SetOllama(OllamaStatus(state, missing, answered));
    }

    /// <summary>Where a missing or rejected token is entered.</summary>
    private const string TokenCard = "setup#token";

    /// <summary>The server's line after an answer (<paramref name="appVersion"/>: of the server app, when connected).</summary>
    internal static ConnectionStatus ServerStatus(ServerAnswer answer, string appVersion) => answer switch
    {
        ServerAnswer.Connected => new(ConnectionTone.Ok, Strings.Side_NextcloudOk, L10n.Format(Strings.Side_ServerApp, appVersion)),
        ServerAnswer.Rejected => new(ConnectionTone.Failed, Strings.Side_NextcloudRejected, Target: TokenCard),
        _ => new(ConnectionTone.Failed, Strings.Side_NextcloudUnreachable),
    };

    /// <summary>
    /// Ollama's line: the state of its last check (null: the check at the app start is still going) and, while it runs,
    /// the configured models it does not have and whether it answered at all.
    /// </summary>
    internal static ConnectionStatus OllamaStatus(OllamaStart? state, IReadOnlyList<string> missing, bool answered) => state switch
    {
        null => new(ConnectionTone.Checking, Strings.Side_OllamaChecking),
        OllamaStart.NotInstalled => new(ConnectionTone.Failed, Strings.Side_OllamaMissing),
        OllamaStart.AlreadyRunning or OllamaStart.Started when !answered => new(ConnectionTone.Failed, Strings.Side_OllamaNoAnswer),
        OllamaStart.AlreadyRunning or OllamaStart.Started when missing.Count > 0 =>
            new(ConnectionTone.Failed, Strings.Side_ModelsMissing, L10n.Format(Strings.Side_ModelsMissingDetail, string.Join(", ", missing))),
        OllamaStart.Started => new(ConnectionTone.Ok, Strings.Side_OllamaOk, Strings.Side_OllamaStarted),
        OllamaStart.AlreadyRunning => new(ConnectionTone.Ok, Strings.Side_OllamaOk),
        _ => new(ConnectionTone.Failed, Strings.Side_OllamaFailed),
    };

    /// <summary>An account and token, without keeping the token.</summary>
    private static int Key(Uri url, string token) => HashCode.Combine(url.AbsoluteUri, StringComparer.Ordinal.GetHashCode(token));

    private void SetServer(ConnectionStatus status)
    {
        if (status != Server)
        {
            Server = status;
            Changed?.Invoke();
        }
    }

    private void SetOllama(ConnectionStatus status)
    {
        if (status != Ollama)
        {
            Ollama = status;
            Changed?.Invoke();
        }
    }
}

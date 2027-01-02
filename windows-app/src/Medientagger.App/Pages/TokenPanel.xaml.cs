using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Token of the server app (setup card "Token" and step 3 of the setup assistant): saving checks it once against the
/// server (whoami: right user?) and stores it in the Windows credential store only - never in a file or the log.
/// </summary>
public partial class TokenPanel : UserControl
{
    private AppSession? _session;

    public TokenPanel()
    {
        InitializeComponent();
        WithPurpose = true;
    }

    /// <summary>
    /// Whether the hint above the field starts with what the token is for; the setup assistant says that in the
    /// introduction of its step, the hint then only says where the token comes from.
    /// </summary>
    public bool WithPurpose
    {
        get => WhereText.Text.StartsWith(Strings.Setup_TokenPurpose, StringComparison.Ordinal);
        set => WhereText.Text = value ? Strings.Setup_TokenPurpose + "\n" + Strings.Setup_TokenWhere : Strings.Setup_TokenWhere;
    }

    /// <summary>A token was saved or removed.</summary>
    public event Action? TokenChanged;

    /// <summary>A token is stored for the account (after <see cref="Show"/>).</summary>
    public bool HasToken { get; private set; }

    public void Show(AppSession session)
    {
        _session = session;
        RefreshTokenStatus();
    }

    /// <summary>The state or the outcome of saving as a box by its sign; empty hides it.</summary>
    private void ShowStatus(string text) => StatusBox.Show(TokenStatusBox, TokenStatus, text);

    private void RefreshTokenStatus()
    {
        var ctx = _session!.Context;
        if (ctx is null)
        {
            ShowStatus("");
            SaveTokenButton.IsEnabled = DeleteTokenButton.IsEnabled = false;
            HasToken = false;
            return;
        }
        bool stored;
        string? problem = null;
        try
        {
            stored = _session.Vault.Load(ctx.Account.Url) is not null;
        }
        catch (CredentialException e)
        {
            problem = Strings.Setup_TokenUnreadable;
            _session.Log.Error("Setup", "Stored token not readable", e);
            stored = false;
        }
        HasToken = stored;
        ShowStatus(problem ?? (stored ? Strings.Setup_TokenStored : Strings.Setup_TokenNone));
        DeleteTokenButton.IsEnabled = stored;
        SaveTokenButton.IsEnabled = true;
    }

    private async void SaveToken_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session?.Context;
        if (_session is null || ctx is null)
        {
            return;
        }
        var token = TokenBox.Password.Trim();
        TokenBox.Clear();
        if (!TokenVault.IsValidToken(token))
        {
            ShowStatus(Strings.Setup_TokenFormat);
            _session.Log.Warn("Setup", "Token not saved: wrong format");
            return;
        }
        SaveTokenButton.IsEnabled = false;
        try
        {
            // saving is the user's explicit "try this token": one new attempt even if the server rejected it earlier
            // (otherwise a rejected token is never sent again, see ServerClient.WasRejected)
            ServerClient.Forgive(token);
            using var client = new ServerClient(ctx.Account.Url, token);
            var me = await client.WhoAmIAsync();
            var (user, appVersion) = me;
            if (user != ctx.Account.User)
            {
                ShowStatus(L10n.Format(Strings.Setup_TokenWrongUser, user, ctx.Account.User));
                _session.Log.Warn("Setup", $"Token not saved: belongs to '{user}', expected '{ctx.Account.User}'");
                return;
            }
            _session.Vault.Store(ctx.Account.Url, token);
            RefreshTokenStatus();
            ShowStatus(TokenStatus.Text + "\n" + L10n.Format(Strings.Setup_TokenChecked, user, appVersion)); // a paragraph of its own
            _session.Log.Info("Setup", $"Token saved (user {user}, server app {appVersion})");
            await _session.NoteDevicesAsync(client, me); // the token's PC gets the computer name on the server (while unnamed)
            _session.Connections.NoteServer(ctx.Account.Url, token, appVersion); // the side bar: connected, without asking again
            TokenChanged?.Invoke();
            if (me.ReportsLanguage)
            {
                _session.NoteAccountLanguage(me.Language); // may rebuild the window in the account's language
            }
        }
        catch (ServerAuthException)
        {
            ShowStatus(Strings.Setup_TokenRejected);
            _session.Log.Warn("Setup", "Token not saved: rejected by the server");
        }
        catch (Exception ex) when (ex is ServerApiException or HttpRequestException or TaskCanceledException or CredentialException)
        {
            ShowStatus(Strings.Setup_TokenError);
            _session.Log.Error("Setup", "Token not saved", ex);
        }
        finally
        {
            SaveTokenButton.IsEnabled = true;
        }
    }

    private void DeleteToken_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session?.Context;
        if (_session is not null && ctx is not null
            && AppDialog.Confirm(Window.GetWindow(this), DialogTone.Question, Strings.Setup_TokenDeleteQuestion, Strings.Setup_TokenDeleteText,
                Strings.Dialog_RemoveToken))
        {
            _session.Vault.Delete(ctx.Account.Url);
            _session.Log.Info("Setup", "Token removed from this PC");
            RefreshTokenStatus();
            _ = _session.Connections.RefreshAsync(askServer: true); // the side bar: no token
            TokenChanged?.Invoke();
        }
    }
}

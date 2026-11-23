using System.Diagnostics;
using JoltaFFI;

namespace Jolta.Accounts;

/// <summary>
/// Coordinates browser-based OAuth flows (initial sign-in, re-authorization, and calendar consent)
/// backed by Rust's JoltaFFI.Core. Tracks an attempt counter so cancelled or superseded sessions
/// never overwrite UI state with stale errors.
/// </summary>
public sealed class OAuthCoordinator
{
    private readonly AppModel _model;
    private SignIn? _activeSession;
    private long _attempt;

    public bool IsWaiting { get; private set; }
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public OAuthCoordinator(AppModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    /// <summary>
    /// Starts a browser sign-in for a new Google or Microsoft 365 account.
    /// </summary>
    public Task<AccountInfo?> SignInAsync(OAuthProvider provider)
    {
        return RunFlowAsync(
            () => _model.Core.BeginSignIn(provider),
            account => $"Signed in as {account.Address}. Jolta is syncing it now.");
    }

    /// <summary>
    /// Re-authorizes an existing Google or Microsoft 365 account in the system browser.
    /// </summary>
    public Task<AccountInfo?> SignInAgainAsync(long accountId)
    {
        return RunFlowAsync(
            () => _model.Core.BeginSignInAgain(accountId),
            account => account.Id == accountId
                ? $"Signed in again as {account.Address}. Jolta is syncing."
                : $"Signed in as {account.Address}, a different account; it was added separately.");
    }

    /// <summary>
    /// Requests browser consent to enable calendar sync for an existing OAuth account.
    /// </summary>
    public async Task<bool> ConnectCalendarAsync(long accountId)
    {
        var account = await RunFlowAsync(
            () => _model.Core.BeginCalendarConsent(accountId),
            a => $"Connected calendar for {a.Address}.");
        return account is not null;
    }

    /// <summary>
    /// Cancels the active browser sign-in session, if any, and clears waiting/error state.
    /// </summary>
    public void Cancel()
    {
        _attempt++;
        var session = _activeSession;
        _activeSession = null;
        if (session is not null)
        {
            TryCancel(session);
        }

        if (IsWaiting || LastError is not null)
        {
            IsWaiting = false;
            LastError = null;
            StateChanged?.Invoke();
        }
    }

    private async Task<AccountInfo?> RunFlowAsync(
        Func<Task<SignIn>> begin,
        Func<AccountInfo, string> successMessage)
    {
        // Cancel any previously active session so superseded attempts never report stale errors.
        if (_activeSession is { } previous)
        {
            _activeSession = null;
            TryCancel(previous);
        }

        long attempt = ++_attempt;
        IsWaiting = true;
        LastError = null;
        StateChanged?.Invoke();

        if (!_model.NeedsAccount)
        {
            _model.ShowToast("Continue in your browser…");
        }

        SignIn? session = null;
        try
        {
            session = await begin();

            // Cancelled or superseded while Rust set up the local listener.
            if (attempt != _attempt || !IsWaiting)
            {
                TryCancel(session);
                return null;
            }

            _activeSession = session;

            var url = session.Url();
            if (!string.IsNullOrWhiteSpace(url))
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }

            var account = await session.Finish();

            if (attempt != _attempt)
            {
                return null;
            }

            _activeSession = null;
            IsWaiting = false;
            LastError = null;

            _model.ReloadAccountsAsync();
            _model.ShowToast(successMessage(account));
            StateChanged?.Invoke();

            return account;
        }
        catch (Exception ex)
        {
            if (attempt != _attempt || !IsWaiting)
            {
                return null;
            }

            _activeSession = null;
            IsWaiting = false;
            LastError = $"Sign-in failed: {FormatError(ex)}";

            if (!_model.NeedsAccount)
            {
                _model.ShowToast(LastError);
            }

            StateChanged?.Invoke();
            return null;
        }
        finally
        {
            if (session is not null)
            {
                if (ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                }

                try { session.Dispose(); } catch { }
            }
        }
    }

    private static void TryCancel(SignIn session)
    {
        try { session.Cancel(); } catch { }
    }

    /// <summary>
    /// Extracts the clean user-facing message from UniFFI CoreException variants.
    /// </summary>
    internal static string FormatError(Exception ex) => ex switch
    {
        CoreException.SignIn s => s.message,
        CoreException.Failed f => f.message,
        CoreException.Query q => q.message,
        CoreException.NotFound n => n.message,
        _ => ex.Message,
    };
}

using BlazecoinWallet.Core.Services;
using Microsoft.AspNetCore.Components;

namespace BlazecoinWallet.Maui.Components;

/// <summary>Base for the daemon-dependent pages, lifting the copy-pasted
/// "connection check + DaemonError + Retry" wiring out of ~8 components (SOLID
/// audit #8). A page renders <c>&lt;DaemonError Message="@_connError"
/// OnRetry="RetryConnAsync" /&gt;</c> when <see cref="_connError"/> is non-null,
/// sets it from <see cref="CheckDaemonAsync"/> during its load lifecycle, and
/// overrides <see cref="OnDaemonReconnectedAsync"/> with whatever data reload it
/// needs after a successful retry.</summary>
public abstract class DaemonAwareComponent : ComponentBase
{
    // The liveness probe lives on INodeRpc; the one BlazecoindRpcService singleton
    // backs it, so this resolves the same instance the pages use for their own RPC.
    [Inject] protected INodeRpc DaemonConn { get; set; } = default!;

    // Has the node's port looked at afresh when the app has stopped sending to it.
    [Inject] protected BlazecoinWallet.Maui.Services.Ownership.IDaemonRecovery DaemonRecovery { get; set; } = default!;

    /// <summary>Human-readable offline message, or null when the daemon is
    /// reachable. Bound by the page's DaemonError markup.</summary>
    protected string? _connError;

    /// <summary>Probe the daemon, store the result in <see cref="_connError"/>, and
    /// return true when it's reachable. Pages call this where they used to assign
    /// <c>_connError = await Rpc.CheckConnectionAsync()</c>.</summary>
    protected async Task<bool> CheckDaemonAsync()
    {
        _connError = await DaemonConn.CheckConnectionAsync();
        _nodeDidNotAnswer = _connError != null;
        return _connError == null;
    }

    // True while the message on screen is the node's own failure to answer, and not one a page
    // put there after the node had answered (a list that failed to load is not cured by asking
    // the node whether it is there).
    private bool _nodeDidNotAnswer;

    /// <summary>Wired to the DaemonError panel's <c>OnAskAgain</c>: the panel calls it every few
    /// seconds while it is on screen. Asks the node once more and, if it answers now, reloads
    /// the page as a successful Retry does (second Mac run of 2026-12-23: after Retry had started
    /// the node the panel said "starting ... Click Retry in a moment" and stayed so, with the
    /// node long up, until it was clicked again).
    /// <para>It only ever asks. Nothing is re-established and nothing is started: when the app
    /// has stopped sending to the port (the node died, or something else holds the port) it
    /// does nothing at all, and the panel waits for the user's Retry.</para></summary>
    protected async Task AskAgainAsync()
    {
        if (_retryingConn || !_nodeDidNotAnswer || !DaemonRecovery.NodeExpected) return;
        _retryingConn = true;
        try
        {
            if (await CheckDaemonAsync())
                await OnDaemonReconnectedAsync();
        }
        finally
        {
            _retryingConn = false;
        }
        StateHasChanged();
    }

    /// <summary>Page-specific data reload run after a successful Retry (e.g. reload
    /// transactions, wallets, or restart a watcher). Default: nothing.</summary>
    protected virtual Task OnDaemonReconnectedAsync() => Task.CompletedTask;

    /// <summary>Wired to the DaemonError "Retry" button. Re-probes and, if back
    /// online, runs the page's <see cref="OnDaemonReconnectedAsync"/>.</summary>
    /// <remarks>First has the node's port looked at afresh if the app had stopped sending to it
    /// (review of 2026-12-23): after the wallet's node died, a page's Retry only asked again and
    /// was refused again, for ever; nothing short of restarting the wallet started the node.</remarks>
    protected async Task RetryConnAsync()
    {
        // One at a time, whatever button it is wired to (second review of 2026-12-23).
        if (_retryingConn) return;
        _retryingConn = true;
        try
        {
            await DaemonRecovery.RecoverAsync();
            if (await CheckDaemonAsync())
                await OnDaemonReconnectedAsync();
        }
        finally
        {
            _retryingConn = false;
        }
        StateHasChanged();
    }

    private bool _retryingConn;
}

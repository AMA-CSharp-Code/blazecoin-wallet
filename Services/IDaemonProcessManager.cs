namespace BlazecoinWallet.Maui.Services;

/// <summary>Owns the local <c>blazecoind</c> process lifecycle for the desktop GUI:
/// launches it on startup if nothing is on its port, and gracefully stops it when
/// the app closes — but ONLY if this app started it. A node that was already running
/// is used, and left running on close, only when it is shown to be this wallet's own
/// (another window of the wallet started it) or the user vouched for it with
/// <c>--externaldaemon=1</c> (e.g. one kept up for solo-proxy mining). Anything else
/// on the port is not talked to at all (bug-bounty report 2026-12-23).</summary>
public interface IDaemonProcessManager
{
    /// <summary>True if this app launched the daemon and it is running (so it should stop it
    /// on exit). False if a node that was already running is being used, or none is.</summary>
    bool WeStartedIt { get; }

    /// <summary>If nothing is listening on the RPC port, launch a node (from the
    /// configured/auto-resolved <c>blazecoind</c> executable — beside the app on
    /// Windows, inside the .app bundle on macOS). Launches nothing if something is
    /// already there or no executable can be found. Safe to call again: the startup
    /// screen's Retry and a page's Retry do, to have the port looked at afresh. Calls that
    /// overlap are one look: a caller who asks while one is under way is given that one.</summary>
    Task EnsureRunningAsync();

    /// <summary>If this app started the daemon, send a graceful <c>stop</c> and wait
    /// (bounded) for it to exit so LevelDB flushes cleanly. No-op otherwise.</summary>
    Task StopIfOwnedAsync();
}

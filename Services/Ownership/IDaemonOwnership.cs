namespace BlazecoinWallet.Maui.Services.Ownership;

public enum DaemonStartKind
{
    /// <summary>Nothing usable is there: start the wallet's own node.</summary>
    Launch,
    /// <summary>A node the wallet may use is already there (another window of this wallet
    /// started it, or the user vouched for it): start nothing.</summary>
    UseExisting,
    /// <summary>Something is there that the wallet will not talk to: start nothing.</summary>
    Refuse,
}

/// <summary>What to do about the node, and a line for the log saying why.</summary>
/// <param name="Ticket">With <see cref="DaemonStartKind.Launch"/>: what this look hands on to
/// its launch. Null otherwise.</param>
public sealed record DaemonStartDecision(DaemonStartKind Kind, string Why, DaemonLaunchTicket? Ticket = null);

/// <summary>What ONE look that said "launch" carries to the report of that launch: the hold on
/// the per-port lock, the node program the look was made for, and when the RPC cookie had last
/// been written. It travels with the launch, not in the ownership part's own fields (second
/// review of 2026-12-23: kept there, a second look in the same window let go of the lock the
/// first was still launching under, and so undid the one-step rule from inside).</summary>
public sealed class DaemonLaunchTicket(IDisposable? launchLock, string? daemonExe, DateTime? cookieWrittenUtc) : IDisposable
{
    private IDisposable? _launchLock = launchLock;

    /// <summary>The node program the look was made for.</summary>
    public string? DaemonExe { get; } = daemonExe;

    /// <summary>When the cookie file had last been written, as seen just before launching.</summary>
    public DateTime? CookieWrittenUtc { get; } = cookieWrittenUtc;

    /// <summary>Lets the next window look. Once only, however often it is called.</summary>
    public void Dispose() => Interlocked.Exchange(ref _launchLock, null)?.Dispose();
}

/// <summary>Decides whose node answers on the wallet's port, and sets the gate accordingly.
/// The process manager tells it what happened (about to start, started, nothing started,
/// stopped) and does what it says; it never decides this itself.</summary>
public interface IDaemonOwnership
{
    /// <summary>Called before any launch. Looks at the port and at the record a sibling window
    /// may have left, and sets the gate for every outcome but
    /// <see cref="DaemonStartKind.Launch"/>. When the answer is Launch, no other look (of
    /// another window of this user, or a second one in this window) gets past the lock until the
    /// decision's ticket is handed to <see cref="Launched"/> or <see cref="NothingLaunched"/>, or
    /// disposed: one of these must follow.</summary>
    /// <param name="daemonExe">The node program this window would launch, or null if it has none.</param>
    Task<DaemonStartDecision> BeforeLaunchAsync(string? daemonExe);

    /// <summary>This window started the node. The gate opens once that process, and no other,
    /// is what listens on the port.</summary>
    /// <param name="ticket">The ticket of the look that called for this launch.</param>
    /// <param name="startedUtc">The process's start time, or null if it could not be read.</param>
    void Launched(DaemonLaunchTicket ticket, int pid, DateTime? startedUtc, Func<bool> isAlive);

    /// <summary>A launch was called for, but there was nothing to launch or it failed.</summary>
    void NothingLaunched(DaemonLaunchTicket ticket);

    /// <summary>The node this window started has exited.</summary>
    void Stopped();
}

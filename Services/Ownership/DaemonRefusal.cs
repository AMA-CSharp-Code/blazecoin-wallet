namespace BlazecoinWallet.Maui.Services.Ownership;

public enum DaemonRefusalReason
{
    /// <summary>Nothing has been decided yet (the app has not looked, or looking failed).</summary>
    NotEstablished,
    /// <summary>Something was already listening on the port and it is not a node this wallet started.</summary>
    ForeignListener,
    /// <summary>The wallet's node is running but another program answers on its port.</summary>
    PortTaken,
    /// <summary>The node the wallet was using is no longer running.</summary>
    NodeStopped,
    /// <summary>Nothing listens and the wallet has no node of its own to start.</summary>
    NoNodeToStart,
    /// <summary>The configured address is another computer.</summary>
    NotOnThisComputer,
    /// <summary>On this computer the wallet cannot check who answers on the port.</summary>
    CannotVerify,
    /// <summary>The node another window started is running but has not answered for a long time.</summary>
    SiblingNodeSilent,
    /// <summary>A request was addressed to something other than the configured node address.</summary>
    WrongEndpoint,
}

/// <summary>Why the wallet is not sending anything to its node address, in words for the user.
/// The texts live here, in one place, so the startup screen, a page's error panel and the log
/// all say the same true thing (bug-bounty report 2026-12-23: the old log line said "RPC will
/// fail until it's freed" while every request went to the listener).</summary>
public sealed record DaemonRefusal(DaemonRefusalReason Reason, string Title, string Message, string? Hint = null)
{
    /// <summary>The command-line switch that tells the wallet to use a node it did not start.</summary>
    public const string OptInSwitch = "--externaldaemon=1";

    private const string PortInUse = "Another program is using the wallet's port";

    private static string OptIn(string whatItIs) =>
        $"If {whatItIs} is your own blazecoind, started outside this wallet, close the wallet and start it with {OptInSwitch} on its command line. "
        + "The wallet then uses whatever is listening there, on your word that it is yours.";

    public static DaemonRefusal NotEstablished(DaemonEndpoint e) => new(DaemonRefusalReason.NotEstablished,
        "The wallet has not started its node yet",
        $"The wallet has not yet established that what answers on {e.Display} is its own Blazecoin node, so it has not sent it anything. Click Retry.");

    public static DaemonRefusal ForeignListener(DaemonEndpoint e) => new(DaemonRefusalReason.ForeignListener,
        PortInUse,
        $"Something else on this computer is already listening on {e.Display}, the port this wallet uses to talk to its own Blazecoin node, and the wallet did not start it. "
        + "The wallet has not sent it anything: no password, no passphrase and no wallet data. "
        + "Close the other program, or restart the computer, then click Retry.",
        OptIn("that program"));

    public static DaemonRefusal PortTaken(DaemonEndpoint e) => new(DaemonRefusalReason.PortTaken,
        PortInUse,
        $"The wallet's Blazecoin node is running, but another program, one the wallet did not start, is listening on {e.Display}, the port the node needs. "
        + "The wallet has not sent it anything. Close the other program, or restart the computer, then close the wallet and open it again.");

    public static DaemonRefusal NodeStopped(DaemonEndpoint e) => new(DaemonRefusalReason.NodeStopped,
        "The wallet's Blazecoin node has stopped",
        $"The Blazecoin node this wallet was using is no longer running, so the wallet has stopped sending to {e.Display}. "
        + "Click Retry to start it again. If the node stops again, its debug.log says why.");

    public static DaemonRefusal NoNodeToStart(DaemonEndpoint e) => new(DaemonRefusalReason.NoNodeToStart,
        "No Blazecoin node to use",
        $"Nothing is listening on {e.Display} and the wallet could not start a Blazecoin node of its own. The wallet has sent nothing. "
        + "Reinstall the wallet, then open it again.",
        OptIn("the node you mean to use"));

    public static DaemonRefusal NotOnThisComputer(DaemonEndpoint e) => new(DaemonRefusalReason.NotOnThisComputer,
        "The wallet's node address is not this computer",
        $"The wallet is set to use a node at {e.Display}. That is not this computer, so it is not a node this wallet started, and the wallet has not sent it anything.",
        OptIn("that node"));

    public static DaemonRefusal CannotVerify(DaemonEndpoint e) => new(DaemonRefusalReason.CannotVerify,
        "The wallet cannot check who is using its port",
        $"On this computer the wallet cannot check that what answers on {e.Display} is the Blazecoin node it started, so it has not sent it anything.",
        OptIn("what answers there"));

    /// <summary>While a window waits for the node another window started. It does not say
    /// "starting": that node may be the one of a window just closed, on its way out.</summary>
    public static string WaitingForSiblingNode(DaemonEndpoint e) =>
        $"The Blazecoin node that another window of this wallet started is not answering on {e.Display} yet: "
        + "it may still be starting, or it may be shutting down after its window was closed.";

    public static DaemonRefusal SiblingNodeSilent(DaemonEndpoint e, TimeSpan waited) => new(DaemonRefusalReason.SiblingNodeSilent,
        "The wallet's Blazecoin node is not answering",
        $"The Blazecoin node that another window of this wallet started is running but has not answered on {e.Display} for {(int)waited.TotalMinutes} minutes. "
        + "It may be shutting down, which can take a while: wait for it to finish, or end it (the program is called blazecoind), then click Retry. "
        + "The wallet has not sent it anything.");

    public static DaemonRefusal WrongEndpoint(DaemonEndpoint e) => new(DaemonRefusalReason.WrongEndpoint,
        "A request to another address was stopped",
        $"The wallet sends node requests to {e.Display} only. A request addressed elsewhere was stopped before anything was sent.");
}

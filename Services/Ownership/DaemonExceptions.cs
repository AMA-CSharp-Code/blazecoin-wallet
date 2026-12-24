using BlazecoinWallet.Core.Services;   // RpcNotSentException

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>Thrown, before anything is sent, for a node request made while the wallet has not
/// established that what answers on its port is its own node (bug-bounty report 2026-12-23).
/// <para>A <see cref="RpcNotSentException"/>, and through it an
/// <see cref="HttpRequestException"/>, on purpose: the request did not go out, and the many call
/// sites that already treat a transport failure as "no answer" keep doing so. Its message is the
/// refusal's own text and is shown as it stands. The startup screen names this type, ahead of
/// its "still starting" rule, to show the refusal instead of waiting.</para></summary>
public sealed class DaemonNotOursException(DaemonRefusal refusal) : RpcNotSentException(refusal.Message)
{
    public DaemonRefusal Refusal { get; } = refusal;
}

/// <summary>Thrown, before anything is sent, while the node the wallet is to use is running but
/// has not opened its port yet (or the system cannot say just now who holds it). A transport
/// failure like a refused connection, so the startup screen keeps waiting.</summary>
/// <param name="waiting">What is being waited for when it is not this window's own node
/// starting (the node another window started, which may as well be shutting down). The startup
/// screen shows it in place of "the daemon is starting".</param>
public sealed class DaemonNotReadyException(DaemonEndpoint endpoint, string? waiting = null)
    : RpcNotSentException((waiting ?? $"The wallet's Blazecoin node is starting and has not opened {endpoint.Display} yet.") + " Click Retry in a moment.")
{
    public string? Waiting { get; } = waiting;
}

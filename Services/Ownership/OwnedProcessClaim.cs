using System.Net;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>The claim "this process is the wallet's node and it is what answers on the port".
/// It holds while the process is alive AND the operating system says that process owns every
/// listener a connection to the node address can land on. A node that has not opened its port
/// yet is "not yet"; a dead process, or another process on the port, breaks it.
/// <para>Who listens is asked afresh on every check (how fresh the answer is, is the inspector's
/// business). When the inspector cannot say, it depends on WHY (review of 2026-12-23):</para>
/// <list type="bullet">
/// <item>an inspector that is there and could not tell this once (a helper program that timed
///       out) will be able to tell shortly: "not yet". Taking weaker evidence then would let a
///       request go to whatever won the port while the wallet's node held another address;</item>
/// <item>a platform with no inspector at all: <paramref name="weakerEvidence"/> stands in if
///       there is any (for a node this window launched: it wrote a fresh RPC cookie after the
///       launch, which it does only once its RPC server is bound). With none, it cannot be shown
///       and the claim is broken: unknown is never "ours".</item>
/// </list></summary>
public sealed class OwnedProcessClaim(
    int pid,
    Func<bool> isAlive,
    DaemonEndpoint endpoint,
    IListeningPortInspector ports,
    Func<bool>? weakerEvidence = null) : IDaemonClaim
{
    private readonly IReadOnlyList<IPAddress> _targets = endpoint.Addresses();

    public async Task<ClaimCheck> CheckAsync()
    {
        // A node that has died no longer holds the port, and whatever binds it next is not the wallet's.
        if (!isAlive()) return ClaimCheck.Broken(DaemonRefusal.NodeStopped(endpoint));

        var listeners = await ports.ListenersOnAsync(endpoint.Port);
        if (!isAlive()) return ClaimCheck.Broken(DaemonRefusal.NodeStopped(endpoint));   // it may have died while that was asked

        switch (PortOwnership.Of(listeners, pid, _targets))
        {
            case PortHolder.Ours:
                return ClaimCheck.Holds;
            case PortHolder.Nobody:
                return ClaimCheck.NotYet;
            case PortHolder.SomeoneElse:
                return ClaimCheck.Broken(DaemonRefusal.PortTaken(endpoint));
            default:
                if (ports.CanInspect) return ClaimCheck.NotYet;
                if (weakerEvidence is null) return ClaimCheck.Broken(DaemonRefusal.CannotVerify(endpoint));
                return weakerEvidence() ? ClaimCheck.Holds : ClaimCheck.NotYet;
        }
    }
}

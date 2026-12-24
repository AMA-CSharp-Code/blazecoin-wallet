namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>Answers one question for every node request: may the wallet talk to what is listening
/// on its port? (bug-bounty report 2026-12-23: the wallet sent its credential, and then the
/// wallet passphrases, to whatever had taken the port first.) The answer is a
/// <see cref="DaemonPass"/> or an exception; nothing else lets a request out, and the RPC
/// credential cannot be read without the pass.</summary>
public interface IDaemonGate
{
    /// <summary>Returns a pass when <paramref name="requestUri"/> is the wallet's node address and
    /// what answers there is established as the wallet's own node (or the user vouched for it).
    /// Otherwise throws <see cref="DaemonNotOursException"/>, or
    /// <see cref="DaemonNotReadyException"/> while the wallet's node is still opening its port.
    /// Asynchronous because finding out who holds the port can take a moment on some platforms;
    /// it never blocks the thread that asks.</summary>
    Task<DaemonPass> AdmitAsync(Uri? requestUri);

    /// <summary>Why the gate is closed, or null while it is open or only waiting for the
    /// wallet's node to open its port. For the part that decides whether a page's Retry has
    /// anything to re-establish (review of 2026-12-23).</summary>
    DaemonRefusal? Refusal { get; }
}

/// <summary>Proof that <see cref="IDaemonGate.Admit"/> said yes for one request. Only a gate
/// makes one; <see cref="RpcCredentials.GetBasicAuth"/> asks for it.</summary>
public sealed class DaemonPass
{
    internal DaemonPass() { }
}

/// <summary>The other side of the gate: who sets what it answers. Only the part that decides
/// whose node is listening (<see cref="IDaemonOwnership"/>) uses it.</summary>
public interface IDaemonGateSwitch
{
    /// <summary>Open for as long as <paramref name="claim"/> keeps holding; it is checked again
    /// on every request.</summary>
    void Hold(IDaemonClaim claim);

    /// <summary>Open on the user's word (<c>--externaldaemon=1</c>): no evidence is asked for.</summary>
    void Vouch();

    /// <summary>Closed, with the reason the user is shown.</summary>
    void Refuse(DaemonRefusal why);
}

public enum ClaimState { Holds, NotYet, Broken }

/// <summary>What a claim says when asked: it holds, it does not hold yet (the node is still
/// starting), or it is broken for good, with the reason.</summary>
/// <param name="Waiting">For "not yet": what is being waited for, when that is something other
/// than this window's own node starting.</param>
public readonly record struct ClaimCheck(ClaimState State, DaemonRefusal? Refusal = null, string? Waiting = null)
{
    public static readonly ClaimCheck Holds = new(ClaimState.Holds);
    public static readonly ClaimCheck NotYet = new(ClaimState.NotYet);
    public static ClaimCheck NotYetBecause(string waiting) => new(ClaimState.NotYet, Waiting: waiting);
    public static ClaimCheck Broken(DaemonRefusal why) => new(ClaimState.Broken, why);
}

/// <summary>Evidence that what answers on the port is the wallet's own node, which can be asked
/// again at any time.</summary>
public interface IDaemonClaim
{
    Task<ClaimCheck> CheckAsync();
}

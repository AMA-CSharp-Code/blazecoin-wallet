namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>What a page's Retry does before it asks the node again (review of 2026-12-23). A
/// node that died closes the gate for good, and only the startup screen ever had the port looked
/// at afresh: a page's Retry asked again and was refused again, for ever.</summary>
public interface IDaemonRecovery
{
    /// <summary>If the gate is closed, has the port looked at afresh: the wallet's node is
    /// started again if the port is free, a sibling window's node is taken up if there is one,
    /// or the gate is closed again with the reason that is true now. Does nothing while the gate
    /// is open (and so never launches anything beside a node the user vouched for).</summary>
    Task RecoverAsync();

    /// <summary>True while the gate is open or only waiting for the node to open its port:
    /// there is nothing for Retry to re-establish, so a question that fails now may be answered
    /// in a moment without anything being started. An error panel asks again by itself only
    /// while this holds (first Mac run of 2026-12-23: after Retry had started the node, the
    /// panel went on saying "starting" until it was clicked once more).</summary>
    bool NodeExpected { get; }
}

public sealed class DaemonRecovery(IDaemonGate gate, IDaemonProcessManager daemon) : IDaemonRecovery
{
    public bool NodeExpected => gate.Refusal is null;

    public async Task RecoverAsync()
    {
        if (NodeExpected) return;
        try { await daemon.EnsureRunningAsync(); }
        catch { /* the gate stays closed, and the page's next question says why */ }
    }
}

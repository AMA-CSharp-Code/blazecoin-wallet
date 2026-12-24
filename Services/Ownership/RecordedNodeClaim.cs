using System.Net;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>The claim on a node ANOTHER window of this wallet launched and recorded. The record's
/// process is alive and was started when the record says; what is left to show is that it runs
/// this wallet's blazecoind for this data folder, and that it owns the port.
/// <para>The first of those cannot always be read in a process's first moments (which program it
/// runs is not there yet), and the second is not true until the node has opened its port. Both
/// are "not yet", asked again on every check, so a second window WAITS for the first window's
/// node. It used to take "cannot be read yet" for "not ours", launch a second node onto the same
/// data folder, and overwrite the first node's record with one that was soon left over (review
/// of 2026-12-23).</para>
/// <para>The wait is not open-ended trust: nothing is sent while it lasts, and it ends as soon as
/// something listens on the port. If by then the process is still not shown to be the wallet's
/// node, the listener is refused like any other.</para>
/// <para>Nor is it open-ended in time (second review of 2026-12-23). A window opened while the
/// node of a window just closed is still flushing waits on a node that will never open its port
/// again, and one that hangs would be waited on for ever, under a text that said "starting".
/// After <see cref="WaitFor"/> without an answer the claim is broken, with a text that says what
/// can be done, and Retry looks at everything afresh (the node has exited by then, or it is
/// waited on again). The length: a node opens its RPC port within its first seconds, before it
/// loads the block index, and a shutdown that flushes a large cache takes a minute or two; three
/// minutes is past both without being the half hour the startup screen allows a loading node.</para></summary>
public sealed class RecordedNodeClaim(
    DaemonOwnerRecord record,
    IProcessInspector processes,
    IListeningPortInspector ports,
    DaemonEndpoint endpoint,
    string? daemonExe,
    string dataDir,
    TimeProvider? clock = null) : IDaemonClaim
{
    /// <summary>How long a recorded node that is running may go without answering on the port.</summary>
    public static readonly TimeSpan WaitFor = TimeSpan.FromMinutes(3);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IReadOnlyList<IPAddress> _targets = endpoint.Addresses();
    private readonly object _lock = new();
    private OwnedProcessClaim? _shown;   // set once the process is shown to be the wallet's node
    private long? _silentSince;          // when the present stretch of "not yet" began

    public async Task<ClaimCheck> CheckAsync()
    {
        var check = await JudgeAsync();
        lock (_lock)
        {
            if (check.State != ClaimState.NotYet)
            {
                _silentSince = null;
                return check;
            }
            _silentSince ??= _clock.GetTimestamp();
            var silent = _clock.GetElapsedTime(_silentSince.Value);
            return silent >= WaitFor
                ? ClaimCheck.Broken(DaemonRefusal.SiblingNodeSilent(endpoint, silent))
                : ClaimCheck.NotYetBecause(DaemonRefusal.WaitingForSiblingNode(endpoint));
        }
    }

    private async Task<ClaimCheck> JudgeAsync()
    {
        OwnedProcessClaim? shown;
        lock (_lock) shown = _shown;
        if (shown is not null) return await shown.CheckAsync();

        var live = processes.Find(record.Pid);
        var verdict = DaemonAdoption.Judge(record, live, daemonExe, dataDir).Verdict;
        if (live is null || verdict == AdoptionVerdict.Stale) return ClaimCheck.Broken(DaemonRefusal.NodeStopped(endpoint));

        if (verdict == AdoptionVerdict.Ours)
        {
            // No weaker evidence here: a node this window did not launch is ours only if the
            // operating system shows it owning the port.
            lock (_lock) shown = _shown ??= new OwnedProcessClaim(record.Pid, live.IsAlive, endpoint, ports);
            return await shown.CheckAsync();
        }

        return PortOwnership.AnyoneListens(await ports.ListenersOnAsync(endpoint.Port), _targets)
            ? ClaimCheck.Broken(DaemonRefusal.ForeignListener(endpoint))
            : ClaimCheck.NotYet;
    }
}

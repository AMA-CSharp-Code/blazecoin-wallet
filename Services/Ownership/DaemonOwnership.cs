using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BlazecoinWallet.Maui.Services.Ownership;

/// <summary>The default <see cref="IDaemonOwnership"/> (bug-bounty report 2026-12-23).
/// What counts as the wallet's own node:
/// <list type="bullet">
/// <item>a process THIS window launched, once the operating system shows that process as the
///       owner of the listening port. The port must have been free before the launch: a
///       listener that was there first is never ours, whatever it says about itself;</item>
/// <item>a process ANOTHER window of this wallet launched, found through the record that window
///       left in the user's own folder and checked against the live process (same start time,
///       same blazecoind program, same data folder) and against the port's owner;</item>
/// <item>with <c>--externaldaemon=1</c> only: whatever listens, on the user's word.</item>
/// </list>
/// Nothing is sent to the port to find any of this out.
/// <para>Looking and launching are one step across the windows of a user (review of 2026-12-23):
/// a per-port lock is held from the look until the launched node is recorded, a living node's
/// record is never replaced, and a recorded node that has not opened its port yet is waited for.
/// Two windows opened together used to launch a node each; the second node's record replaced the
/// first's, was then left over when that node exited on the data folder's lock, and every later
/// window refused the first node as a stranger.</para></summary>
public sealed class DaemonOwnership : IDaemonOwnership
{
    private readonly DaemonEndpoint _endpoint;
    private readonly IDaemonGateSwitch _gate;
    private readonly IDaemonOwnerRecordStore _records;
    private readonly IProcessInspector _processes;
    private readonly IListeningPortInspector _ports;
    private readonly RpcCredentials _credentials;
    private readonly IDaemonLaunchLock _locks;
    private readonly ITcpProbe _probe;
    private readonly ILogger<DaemonOwnership>? _log;
    private readonly TimeProvider? _clock;
    private readonly bool _externalDaemon;
    private DaemonOwnerRecord? _mine;           // the record this window wrote for the node it launched

    public DaemonOwnership(
        IConfiguration config,
        DaemonEndpoint endpoint,
        IDaemonGateSwitch gate,
        IDaemonOwnerRecordStore records,
        IProcessInspector processes,
        IListeningPortInspector ports,
        RpcCredentials credentials,
        IDaemonLaunchLock locks,
        ITcpProbe probe,
        ILogger<DaemonOwnership>? log = null,
        TimeProvider? clock = null)
    {
        _clock = clock;
        _endpoint = endpoint;
        _gate = gate;
        _records = records;
        _processes = processes;
        _ports = ports;
        _credentials = credentials;
        _locks = locks;
        _probe = probe;
        _log = log;
        _externalDaemon = IsOn(config[ExternalDaemonKey]);
    }

    /// <summary><c>Blazecoind:ExternalDaemon</c>, set by <c>--externaldaemon=1</c>. OFF unless
    /// given. ON means: "I run my own blazecoind outside this wallet; use whatever is listening
    /// on the RPC address, I vouch for it." The wallet then asks for no evidence at all and
    /// sends that listener its RPC credential and, when the user types one, a wallet passphrase.</summary>
    public const string ExternalDaemonKey = "Blazecoind:ExternalDaemon";

    /// <summary>1, true, yes or on (any case). Anything else, and nothing, is off.</summary>
    public static bool IsOn(string? value) =>
        value?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

    public async Task<DaemonStartDecision> BeforeLaunchAsync(string? daemonExe)
    {
        // This look's own hold on the lock. It is never kept in a field: a second look, in this
        // window or another, waits for it here like anyone else.
        var held = await _locks.AcquireAsync(_endpoint.Port);
        if (held is null)
            _log?.LogWarning("Could not take the launch lock for port {Port}; looking without it.", _endpoint.Port);
        try
        {
            var decision = await DecideAsync(daemonExe);
            if (decision.Kind != DaemonStartKind.Launch) return decision;

            // Kept only across a launch: until this window's node is recorded, nobody else looks.
            var ticket = new DaemonLaunchTicket(held, daemonExe, CookieWrittenUtc());
            held = null;   // the ticket has it now
            return decision with { Ticket = ticket };
        }
        finally
        {
            held?.Dispose();
        }
    }

    private async Task<DaemonStartDecision> DecideAsync(string? daemonExe)
    {
        if (_externalDaemon)
        {
            _gate.Vouch();
            return await _probe.AcceptsAsync(_endpoint.Host, _endpoint.Port)
                ? new(DaemonStartKind.UseExisting, $"Something is listening on {_endpoint.Display} and {DaemonRefusal.OptInSwitch} was given: using it on the user's word, with no check of what it is (it is not stopped on exit).")
                : new(DaemonStartKind.Launch, $"Nothing is listening on {_endpoint.Display} yet ({DaemonRefusal.OptInSwitch} was given: whatever listens there will be used).");
        }

        if (!_endpoint.IsOnThisComputer)
            return Refuse(DaemonRefusal.NotOnThisComputer(_endpoint),
                $"The node address {_endpoint.Display} is not this computer, so it is not a node this wallet started. Nothing was sent to it and the wallet will not use it.");

        // Taken = the operating system lists a listener there, or a connection is accepted. The
        // connection is opened and closed; not one byte is written to it.
        var listeners = await _ports.ListenersOnAsync(_endpoint.Port);
        var taken = PortOwnership.AnyoneListens(listeners, _endpoint.Addresses())
                    || await _probe.AcceptsAsync(_endpoint.Host, _endpoint.Port);

        if (ClaimFromRecord(daemonExe) is { } claim)
        {
            var state = (await claim.CheckAsync()).State;
            // "Not yet" with a free port is a sibling window's node that is still starting: it is
            // waited for. A second node on the same data folder would only exit on its lock.
            if (state == ClaimState.Holds || (state == ClaimState.NotYet && !taken))
            {
                _gate.Hold(claim);
                return new(DaemonStartKind.UseExisting, state == ClaimState.Holds
                    ? $"The node on {_endpoint.Display} was started by another window of this wallet (its record and the port's owner agree): using it (it is not stopped when this window closes)."
                    : $"Another window of this wallet has recorded a node for {_endpoint.Display} that has not opened the port yet: waiting for it, not starting a second.");
            }
        }

        if (taken)
            return Refuse(DaemonRefusal.ForeignListener(_endpoint),
                $"Port {_endpoint.Display} is in use by a program this wallet did not start. Nothing was sent to it and the wallet will not use it.");

        return new(DaemonStartKind.Launch, $"Nothing is listening on {_endpoint.Display}.");
    }

    public void Launched(DaemonLaunchTicket ticket, int pid, DateTime? startedUtc, Func<bool> isAlive)
    {
        try
        {
            // With --externaldaemon=1 the gate is already open on the user's word and stays so.
            if (!_externalDaemon)
                _gate.Hold(new OwnedProcessClaim(pid, isAlive, _endpoint, _ports, FreshCookieEvidence(ticket.CookieWrittenUtc)));

            if (startedUtc is not { } started) return;   // nothing a sibling window could check
            if (LivingNodeOfAnotherWindow(pid, ticket.DaemonExe) is { } theirs)
            {
                // Not replaced: that record is how every window finds the node that is running.
                // This window's own node will exit on the data folder's lock; Retry then finds theirs.
                _log?.LogWarning("Another window's node (pid {Pid}) is already recorded for port {Port} and is running; its record is left as it is.", theirs.Pid, _endpoint.Port);
                return;
            }
            _mine = new DaemonOwnerRecord(pid, started.Ticks, _endpoint.Port, _credentials.DataDir);
            _records.Write(_mine);
        }
        finally
        {
            ticket.Dispose();
        }
    }

    public void NothingLaunched(DaemonLaunchTicket ticket)
    {
        try
        {
            // With --externaldaemon=1 the wallet waits for the user's node to appear, as it always did.
            if (!_externalDaemon) _gate.Refuse(DaemonRefusal.NoNodeToStart(_endpoint));
        }
        finally
        {
            ticket.Dispose();
        }
    }

    public void Stopped()
    {
        if (_mine is null) return;
        _records.Remove(_mine);
        _mine = null;
    }

    private DaemonStartDecision Refuse(DaemonRefusal why, string logLine)
    {
        _gate.Refuse(why);
        return new(DaemonStartKind.Refuse, logLine);
    }

    // A claim on the process a sibling window recorded, or null when there is no record of a
    // process that is still that process. A record whose process is gone is removed here.
    private RecordedNodeClaim? ClaimFromRecord(string? daemonExe)
    {
        var record = _records.Read(_endpoint.Port);
        if (record is null) return null;

        var live = _processes.Find(record.Pid);
        var (verdict, why) = DaemonAdoption.Judge(record, live, daemonExe, _credentials.DataDir);
        if (verdict == AdoptionVerdict.Stale)
        {
            _records.Remove(record);
            _log?.LogInformation("Removed a left-over node record for port {Port}: {Why}.", _endpoint.Port, why);
            return null;
        }
        if (!DaemonAdoption.IsTheRecordedProcess(record, live))
        {
            _log?.LogWarning("A node record for port {Port} was not accepted: {Why}.", _endpoint.Port, why);
            return null;
        }
        if (verdict != AdoptionVerdict.Ours)
            _log?.LogWarning("The process recorded for port {Port} is running but is not shown to be this wallet's node: {Why}.", _endpoint.Port, why);
        // The claim asks all of this again each time it is checked.
        return new RecordedNodeClaim(record, _processes, _ports, _endpoint, daemonExe, _credentials.DataDir, _clock);
    }

    // The record of a node some other process of this user launched, when that node is running
    // and is (or, in its first moments, may yet be shown to be) this wallet's node.
    private DaemonOwnerRecord? LivingNodeOfAnotherWindow(int ownPid, string? daemonExe)
    {
        var record = _records.Read(_endpoint.Port);
        if (record is null || record.Pid == ownPid) return null;
        var live = _processes.Find(record.Pid);
        var verdict = DaemonAdoption.Judge(record, live, daemonExe, _credentials.DataDir).Verdict;
        var mayYetBeShown = DaemonAdoption.IsTheRecordedProcess(record, live) && live!.ImagePath is null;
        return verdict == AdoptionVerdict.Ours || mayYetBeShown ? record : null;
    }

    // For a node this window launched, on a platform with no way to ask who owns the port: the
    // node writes a new RPC cookie each time it starts, and only after its RPC server is bound.
    // None with rpcuser/rpcpassword configured (the node then writes no cookie).
    private Func<bool>? FreshCookieEvidence(DateTime? before)
    {
        if (_credentials.CookiePath is null) return null;
        return () => CookieWrittenUtc() is { } now && (before is null || now > before);
    }

    private DateTime? CookieWrittenUtc()
    {
        try
        {
            var cookie = _credentials.CookiePath;
            return cookie is not null && File.Exists(cookie) ? File.GetLastWriteTimeUtc(cookie) : null;
        }
        catch { return null; }
    }
}

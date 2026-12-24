using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BlazecoinWallet.Maui.Services.Ownership;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>"Does this process own the port the wallet connects to?": the rule, the claim built
/// on it, and the platform parts that find the listeners (bug-bounty report 2026-12-23).</summary>
public class PortOwnershipTests
{
    private const int Ours = 4242, Other = 6666;
    private static readonly IPAddress[] V4 = [IPAddress.Loopback];
    private static readonly IPAddress[] Localhost = [IPAddress.Loopback, IPAddress.IPv6Loopback];

    private static PortListener L(int pid, string address) => new(pid, IPAddress.Parse(address));

    [Fact]
    public void Not_knowing_is_not_owning()
    {
        Assert.Equal(PortHolder.Unknown, PortOwnership.Of(null, Ours, V4));
        Assert.Equal(PortHolder.Unknown, PortOwnership.Of([L(Ours, "127.0.0.1")], Ours, []));
    }

    [Fact]
    public void Nobody_listening_is_nobody()
    {
        Assert.Equal(PortHolder.Nobody, PortOwnership.Of([], Ours, V4));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void Our_listener_on_the_address_or_on_a_wildcard_is_ours(string bound)
    {
        Assert.Equal(PortHolder.Ours, PortOwnership.Of([L(Ours, bound)], Ours, V4));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    public void Another_process_where_the_connection_can_land_is_someone_else_even_beside_ours(string bound)
    {
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of([L(Other, bound)], Ours, V4));
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of([L(Ours, "127.0.0.1"), L(Other, bound)], Ours, V4));
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of([L(Other, bound), L(Ours, "127.0.0.1")], Ours, V4));
    }

    [Theory]
    [InlineData("192.0.2.7")]
    [InlineData("::1")]
    public void A_listener_on_an_address_the_connection_cannot_land_on_counts_neither_way(string elsewhere)
    {
        Assert.Equal(PortHolder.Ours, PortOwnership.Of([L(Ours, "127.0.0.1"), L(Other, elsewhere)], Ours, V4));
        Assert.Equal(PortHolder.Nobody, PortOwnership.Of([L(Other, elsewhere)], Ours, V4));
        // Ours on the wrong address is not ours where it matters: the node bound only there.
        Assert.Equal(PortHolder.Nobody, PortOwnership.Of([L(Ours, elsewhere)], Ours, V4));
    }

    [Fact]
    public void A_name_that_resolves_to_two_addresses_needs_ours_on_both_and_nobody_elses_on_either()
    {
        Assert.Equal(PortHolder.Ours, PortOwnership.Of([L(Ours, "127.0.0.1"), L(Ours, "::1")], Ours, Localhost));
        Assert.Equal(PortHolder.Nobody, PortOwnership.Of([L(Ours, "127.0.0.1")], Ours, Localhost));
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of([L(Ours, "127.0.0.1"), L(Other, "::1")], Ours, Localhost));
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of([L(Other, "127.0.0.1"), L(Ours, "::1")], Ours, Localhost));
    }

    [Fact]
    public void Anyone_listening_counts_every_process_but_only_where_a_connection_can_land()
    {
        Assert.True(PortOwnership.AnyoneListens([L(Other, "127.0.0.1")], V4));
        Assert.True(PortOwnership.AnyoneListens([L(Other, "0.0.0.0")], V4));
        Assert.False(PortOwnership.AnyoneListens([L(Other, "192.0.2.7")], V4));
        Assert.False(PortOwnership.AnyoneListens([], V4));
        Assert.False(PortOwnership.AnyoneListens(null, V4));
    }

    // ---- the claim ----

    private static readonly DaemonEndpoint Endpoint = new("127.0.0.1", 18443);

    [Fact]
    public void The_claim_holds_while_the_process_lives_and_owns_the_port()
    {
        var ports = new ScriptedPorts();
        ports.OwnedBy(Ours);
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports);

        Assert.Equal(ClaimState.Holds, claim.Check().State);
    }

    [Fact]
    public void A_process_that_has_not_opened_the_port_is_not_yet()
    {
        var ports = new ScriptedPorts();
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports);

        Assert.Equal(ClaimState.NotYet, claim.Check().State);

        ports.OwnedBy(Ours);
        Assert.Equal(ClaimState.Holds, claim.Check().State);
    }

    [Fact]
    public void A_dead_process_breaks_the_claim_whatever_the_port_table_says()
    {
        var alive = true;
        var ports = new ScriptedPorts();
        ports.OwnedBy(Ours);
        var claim = new OwnedProcessClaim(Ours, () => alive, Endpoint, ports);
        Assert.Equal(ClaimState.Holds, claim.Check().State);

        alive = false;
        var check = claim.Check();

        Assert.Equal(ClaimState.Broken, check.State);
        Assert.Equal(DaemonRefusalReason.NodeStopped, check.Refusal!.Reason);
    }

    [Fact]
    public void Another_process_on_the_port_breaks_the_claim_at_the_very_next_look()
    {
        var ports = new ScriptedPorts();
        ports.OwnedBy(Ours);
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports);
        Assert.Equal(ClaimState.Holds, claim.Check().State);

        ports.OwnedBy(Other);
        var check = claim.Check();

        Assert.Equal(ClaimState.Broken, check.State);
        Assert.Equal(DaemonRefusalReason.PortTaken, check.Refusal!.Reason);
    }

    [Fact]
    public void Where_the_platform_cannot_say_who_listens_and_there_is_no_other_evidence_the_claim_is_broken()
    {
        var ports = new NoListeningPortInspector();
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports);

        var check = claim.Check();

        Assert.Equal(ClaimState.Broken, check.State);
        Assert.Equal(DaemonRefusalReason.CannotVerify, check.Refusal!.Reason);
    }

    [Fact]
    public void Where_the_platform_cannot_say_the_weaker_evidence_decides_between_not_yet_and_holds()
    {
        var fresh = false;
        var ports = new NoListeningPortInspector();   // no way to ask at all: the one case weaker evidence is for
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports, weakerEvidence: () => fresh);

        Assert.Equal(ClaimState.NotYet, claim.Check().State);
        fresh = true;
        Assert.Equal(ClaimState.Holds, claim.Check().State);
    }

    [Fact]
    public void An_inspector_that_is_there_but_cannot_tell_right_now_is_not_yet_whatever_weaker_evidence_there_is()
    {
        // One failed look (a helper program that timed out) is not "this platform has no way to
        // ask" (review of 2026-12-23): had the weaker evidence been taken then, a request could
        // have gone to whatever won the port while the wallet's node held another address.
        var ports = new ScriptedPorts { Listeners = null };
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports, weakerEvidence: () => true);

        Assert.Equal(ClaimState.NotYet, claim.Check().State);
        // With no weaker evidence either (a node another window launched), the same: wait, do not give up.
        Assert.Equal(ClaimState.NotYet, new OwnedProcessClaim(Ours, () => true, Endpoint, ports).Check().State);

        ports.OwnedBy(Other);
        Assert.Equal(ClaimState.Broken, claim.Check().State);
    }

    [Fact]
    public void Weaker_evidence_never_outweighs_a_port_table_that_shows_someone_else()
    {
        var ports = new ScriptedPorts();
        ports.OwnedBy(Other);
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports, weakerEvidence: () => true);

        Assert.Equal(ClaimState.Broken, claim.Check().State);
    }

    [Fact]
    public void The_claim_asks_who_listens_every_time_it_is_checked_and_keeps_nothing_of_its_own()
    {
        // How fresh an answer is, is the inspector's business (review of 2026-12-23: the claim
        // used to hold an answer back for an interval the inspector published).
        var ports = new ScriptedPorts();
        ports.OwnedBy(Ours);
        var claim = new OwnedProcessClaim(Ours, () => true, Endpoint, ports);

        claim.Check();
        claim.Check();
        claim.Check();

        Assert.Equal(3, ports.Asked);
    }

    // ---- Windows: the system's own table ----

    [WindowsFact]
    public void Windows_names_this_process_as_the_owner_of_a_port_it_listens_on()
    {
        var inspector = new WindowsListeningPortInspector();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var found = inspector.ListenersOn(port);

            Assert.Equal([new PortListener(Environment.ProcessId, IPAddress.Loopback)], found);
            Assert.Equal(PortHolder.Ours, PortOwnership.Of(found, Environment.ProcessId, V4));
            Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of(found, Environment.ProcessId + 4, V4));
        }
        finally { listener.Stop(); }
    }

    [WindowsFact]
    public void Windows_sees_an_IPv6_listener_too()
    {
        if (!Socket.OSSupportsIPv6) return;   // a machine with IPv6 switched off has no such listener to see
        var inspector = new WindowsListeningPortInspector();
        var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var found = inspector.ListenersOn(port);

            Assert.NotNull(found);
            Assert.Contains(new PortListener(Environment.ProcessId, IPAddress.IPv6Loopback), found);
        }
        finally { listener.Stop(); }
    }

    [WindowsFact]
    public void Windows_answers_nobody_not_unknown_for_a_port_no_one_listens_on()
    {
        var inspector = new WindowsListeningPortInspector();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var found = inspector.ListenersOn(port);

        Assert.NotNull(found);
        Assert.Empty(found);
        Assert.True(inspector.CanInspect);
    }

    [WindowsFact]
    public void The_platform_default_is_the_Windows_table_on_Windows()
    {
        Assert.IsType<WindowsListeningPortInspector>(ListeningPortInspectors.ForThisPlatform());
    }

    [Fact]
    public async Task A_platform_with_no_way_to_ask_never_knows_and_says_that_it_cannot()
    {
        var none = new NoListeningPortInspector();

        Assert.False(none.CanInspect);
        Assert.Null(await none.ListenersOnAsync(18443));
    }

    // ---- macOS / Linux: lsof's machine-readable output ----

    [Fact]
    public void Lsof_output_is_read_into_listeners()
    {
        const string output = "p4242\nf7\nn127.0.0.1:18443\nf8\nn[::1]:18443\np6666\nf3\nn*:18443\n";

        var found = LsofListeningPortInspector.Parse(output, 18443);

        Assert.Equal([L(4242, "127.0.0.1"), L(4242, "::1"), L(6666, "0.0.0.0")], found);
    }

    [Fact]
    public void Lsof_lines_for_another_port_are_left_out_and_no_output_means_nobody()
    {
        Assert.Equal([L(4242, "127.0.0.1")], LsofListeningPortInspector.Parse("p4242\nn127.0.0.1:18443\nn127.0.0.1:18444\n", 18443));
        Assert.Empty(LsofListeningPortInspector.Parse("", 18443)!);
    }

    [Theory]
    [InlineData("n127.0.0.1:18443\n")]             // a socket before any process
    [InlineData("pabc\nn127.0.0.1:18443\n")]       // a process id that is not a number
    [InlineData("p4242\nnsomething-else\n")]       // a name that is not address:port
    [InlineData("p4242\nnlocalhost:18443\n")]      // a name, though -n was asked for
    public void Lsof_output_that_cannot_be_read_is_unknown_never_a_guess(string output)
    {
        Assert.Null(LsofListeningPortInspector.Parse(output, 18443));
    }

    [Fact]
    public async Task Lsof_that_cannot_be_run_is_unknown_but_is_still_an_inspector()
    {
        var silent = new LsofListeningPortInspector(_ => null);
        var broken = new LsofListeningPortInspector(_ => throw new InvalidOperationException("no lsof here"));

        Assert.Null(await silent.ListenersOnAsync(18443));
        Assert.Null(await broken.ListenersOnAsync(18443));
        Assert.True(silent.CanInspect);   // "cannot tell right now", not "no way to ask": weaker evidence is not taken
        Assert.Equal([L(4242, "127.0.0.1")], await new LsofListeningPortInspector(_ => "p4242\nn127.0.0.1:18443\n").ListenersOnAsync(18443));
    }

    // lsof is a program: it is run on a pool thread and awaited, never run on the thread that
    // asks (review of 2026-12-23: it ran under the gate's lock, on the caller's thread, for up
    // to four seconds).

    [Fact]
    public async Task Lsof_is_never_run_on_the_thread_that_asks_and_those_who_ask_meanwhile_share_the_one_look()
    {
        using var release = new ManualResetEventSlim();
        var asker = Environment.CurrentManagedThreadId;
        var ranOn = new List<int>();
        var lsof = new LsofListeningPortInspector(_ =>
        {
            lock (ranOn) ranOn.Add(Environment.CurrentManagedThreadId);
            release.Wait(TimeSpan.FromSeconds(10));   // bounded, so a look made on the asking thread shows as a failure, not a hang
            return "p4242\nn127.0.0.1:18443\n";
        });

        // The program has not answered (it is held): asking returns at once, with the answer still to come.
        var asked = System.Diagnostics.Stopwatch.StartNew();
        var first = lsof.ListenersOnAsync(18443);
        var second = lsof.ListenersOnAsync(18443);
        Assert.True(asked.Elapsed < TimeSpan.FromSeconds(5), "asking waited for the program");
        Assert.False(first.IsCompleted);

        release.Set();
        Assert.Equal([L(4242, "127.0.0.1")], await first);
        Assert.Equal([L(4242, "127.0.0.1")], await second);
        lock (ranOn)
        {
            Assert.Single(ranOn);                       // one look for both
            Assert.DoesNotContain(asker, ranOn);
        }
    }

    [Fact]
    public async Task An_answer_from_lsof_is_never_handed_out_more_than_a_few_seconds_old()
    {
        // Second review of 2026-12-23: a node that is shutting down closes its RPC port before it
        // exits. Whatever takes the port then is not the wallet's, and "ours" must not go on being
        // said for it out of an old answer (it was, for up to twenty seconds).
        var clock = new ManualClock();
        var runs = 0;
        string? output = "p4242\nn127.0.0.1:18443\n";
        var lsof = new LsofListeningPortInspector(_ => { Interlocked.Increment(ref runs); return output; }, clock);
        Assert.Equal(PortHolder.Ours, PortOwnership.Of(await lsof.ListenersOnAsync(18443), 4242, V4));

        // Inside its short life the answer is reused: one look serves a burst of requests.
        clock.Advance(LsofListeningPortInspector.MaxAge);
        Assert.Equal(PortHolder.Ours, PortOwnership.Of(await lsof.ListenersOnAsync(18443), 4242, V4));
        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.True(LsofListeningPortInspector.MaxAge <= TimeSpan.FromSeconds(5));

        // Past it, the port is looked at again BEFORE anything is answered: another process has it now.
        output = "p6666\nn127.0.0.1:18443\n";
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(PortHolder.SomeoneElse, PortOwnership.Of(await lsof.ListenersOnAsync(18443), 4242, V4));
        Assert.Equal(2, Volatile.Read(ref runs));

        // And when the look fails, the old answer is not fallen back on.
        output = null;
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Null(await lsof.ListenersOnAsync(18443));
    }

    [Fact]
    public async Task The_age_of_lsofs_answer_is_counted_from_when_the_look_began_not_from_when_it_came_back()
    {
        // A look that took a while is already that much old when it arrives.
        var clock = new ManualClock();
        var runs = 0;
        var lsof = new LsofListeningPortInspector(_ =>
        {
            Interlocked.Increment(ref runs);
            clock.Advance(LsofListeningPortInspector.MaxAge + TimeSpan.FromSeconds(1));   // the program was slow
            return "p4242\nn127.0.0.1:18443\n";
        }, clock);

        await lsof.ListenersOnAsync(18443);
        await lsof.ListenersOnAsync(18443);

        Assert.Equal(2, Volatile.Read(ref runs));
    }

    // ---- what the system says about a process ----

    [Fact]
    public void The_process_inspector_reads_this_process_start_time_and_program()
    {
        using var me = Process.GetCurrentProcess();

        var facts = new SystemProcessInspector().Find(Environment.ProcessId);

        Assert.NotNull(facts);
        Assert.Equal(me.StartTime.ToUniversalTime(), facts.StartedUtc);
        Assert.Equal(Environment.ProcessPath, facts.ImagePath, ignoreCase: true);
        Assert.True(facts.IsAlive());
    }

    [Fact]
    public void A_process_that_has_exited_is_not_found_and_one_found_earlier_is_no_longer_alive()
    {
        // A harmless child of this test's own: it prints one line and exits.
        var start = new ProcessStartInfo("dotnet", "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var child = Process.Start(start)!;
        var inspector = new SystemProcessInspector();
        var whileRunning = inspector.Find(child.Id);   // may already be gone: then there is nothing to ask
        child.StandardOutput.ReadToEnd();
        child.WaitForExit();

        Assert.Null(inspector.Find(child.Id));
        if (whileRunning is not null) Assert.False(whileRunning.IsAlive());
    }
}

/// <summary>A clock a test moves by hand.</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks;
    public void Advance(TimeSpan by) => _ticks += by.Ticks;
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

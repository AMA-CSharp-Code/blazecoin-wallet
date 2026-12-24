using System.Diagnostics;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Components;
using BlazecoinWallet.Maui.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Two clicks on Retry after the wallet's node died (second review of 2026-12-23). The first click
/// launched the node and recorded it; the second, running beside it, let go of the first one's
/// launch lock, found the record and "used an existing node": one node running, the window no
/// longer knowing it had started it, and so a node left running after the wallet closed.
/// Looking-and-launching is now one flight per window, what a look hands to its launch travels in
/// a ticket of its own, and the button cannot be pressed twice.
/// </summary>
public class DoubleRetryTests
{
    private const string Fresh = "__cookie__:written-by-the-node-this-start";

    private static bool Running(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static async Task WhenUpAsync(AppWiring app)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { await app.Rpc.GetNetworkInfoAsync(); return; }
            catch (HttpRequestException ex) when (ex is not DaemonNotOursException && DateTime.UtcNow < until) { await Task.Delay(50); }
        }
    }

    private static int Launches(AppWiring app)
    {
        lock (app.Log.Lines) return app.Log.Lines.Count(l => l.Message.StartsWith("Launched blazecoind"));
    }

    /// <summary>An ownership part whose look takes as long as the test says.</summary>
    private sealed class SlowOwnership : IDaemonOwnership
    {
        private int _looks;
        public TaskCompletionSource<DaemonStartDecision> Answer { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Looks => Volatile.Read(ref _looks);

        public Task<DaemonStartDecision> BeforeLaunchAsync(string? daemonExe)
        {
            Interlocked.Increment(ref _looks);
            return Answer.Task;
        }

        public void Launched(DaemonLaunchTicket ticket, int pid, DateTime? startedUtc, Func<bool> isAlive) { }
        public void NothingLaunched(DaemonLaunchTicket ticket) { }
        public void Stopped() { }
    }

    [Fact]
    public async Task Calls_that_overlap_are_one_look_and_one_launch_decision()
    {
        using var app = new AppWiring("http://127.0.0.1:18443", null);
        var ownership = new SlowOwnership();
        var manager = new DaemonProcessManager(app.Rpc, app.Config, ownership);

        var startup = manager.EnsureRunningAsync();     // the startup screen
        var retry = manager.EnsureRunningAsync();       // a page's Retry, while that is still under way
        var again = manager.EnsureRunningAsync();

        Assert.Equal(1, ownership.Looks);
        ownership.Answer.SetResult(new DaemonStartDecision(DaemonStartKind.Refuse, "refused"));
        await Task.WhenAll(startup, retry, again);

        // Once that is over, the next call is a look of its own.
        ownership.Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ownership.Answer.SetResult(new DaemonStartDecision(DaemonStartKind.Refuse, "refused"));
        await manager.EnsureRunningAsync();
        Assert.Equal(2, ownership.Looks);
    }

    [WindowsFact]
    public async Task Two_Retries_after_the_node_died_start_one_node_that_the_wallet_still_stops_when_it_closes()
    {
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe);
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 500);
        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);
        var firstNode = FakeNode.Pid(app.DataDir)!.Value;

        FakeNode.Kill(app.DataDir);
        await FakeNode.WaitUntilAsync(() => !Running(firstNode), "the node to be gone");
        await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());

        // Retry, and Retry again while the first is still looking at the port.
        var one = Task.Run(() => app.Daemon.EnsureRunningAsync());
        await Task.Delay(300);
        var two = Task.Run(() => app.Daemon.EnsureRunningAsync());
        await Task.WhenAll(one, two);

        Assert.Equal(2, Launches(app));                 // the first start, and ONE relaunch
        Assert.True(app.Daemon.WeStartedIt);            // and the window still knows the node is its own
        await WhenUpAsync(app);
        var relaunched = FakeNode.Pid(app.DataDir)!.Value;
        Assert.NotEqual(firstNode, relaunched);

        await app.Daemon.StopIfOwnedAsync();            // the window closes

        Assert.False(Running(relaunched));              // no node outlives the wallet
        Assert.Null(app.Records.Read(port));
    }

    [Fact]
    public async Task A_second_look_cannot_let_go_of_the_lock_a_first_look_is_still_launching_under()
    {
        var port = TestPorts.Next();
        var ports = new ScriptedPorts();
        var processes = new ScriptedProcesses();
        using var app = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe, ports: ports, processes: processes);

        var first = await app.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.Equal(DaemonStartKind.Launch, first.Kind);

        // The same window looks again before the first launch is reported. It has to wait its
        // turn like any other window would; it used to release the first look's lock and go on.
        var second = app.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5))));

        var started = DateTime.UtcNow;
        processes.Running(7001, started, FakeNode.Exe);
        app.Ownership.Launched(first.Ticket!, 7001, started, () => processes.Alive(7001));

        Assert.Equal(DaemonStartKind.UseExisting, (await second).Kind);   // it finds the node that was just recorded
        Assert.Equal(7001, app.Records.Read(port)!.Pid);
    }

    [WindowsFact]
    public async Task Once_its_node_has_exited_the_window_no_longer_says_it_has_one_to_stop_and_takes_its_record_away()
    {
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe);
        FakeNode.Configure(app.DataDir, port, Fresh);
        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);
        Assert.True(app.Daemon.WeStartedIt);
        var node = FakeNode.Pid(app.DataDir)!.Value;

        FakeNode.Kill(app.DataDir);
        await FakeNode.WaitUntilAsync(() => !Running(node), "the node to be gone");

        Assert.False(app.Daemon.WeStartedIt);           // nothing to hold the window's close for
        Assert.NotNull(app.Records.Read(port));
        await app.Daemon.StopIfOwnedAsync();
        Assert.Null(app.Records.Read(port));
    }

    [Fact]
    public async Task A_launch_that_fails_gives_its_ticket_up_so_the_next_look_is_not_kept_waiting()
    {
        // A file that is there but is no program: starting it throws.
        var port = TestPorts.Next();
        var notAProgram = Path.Combine(AppWiring.NewFolder("r23-notexe-"), "blazecoind.txt");
        File.WriteAllText(notAProgram, "not a program");
        try
        {
            using var app = new AppWiring($"http://127.0.0.1:{port}", null, exePath: notAProgram, ports: new ScriptedPorts(), processes: new ScriptedProcesses());

            await app.Daemon.EnsureRunningAsync();

            Assert.False(app.Daemon.WeStartedIt);
            Assert.Equal(DaemonRefusalReason.NoNodeToStart, app.Gate.Refusal!.Reason);
            using var free = await new FileDaemonLaunchLock(app.RecordDir, TimeSpan.Zero).AcquireAsync(port);
            Assert.NotNull(free);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(notAProgram)!, recursive: true); } catch { /* best effort */ }
        }
    }

    // ---- the gate, now that asking its claim can take a moment ----

    private sealed class SlowClaim : IDaemonClaim
    {
        public TaskCompletionSource<ClaimCheck> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ClaimCheck> CheckAsync() => Answer.Task;
    }

    [Fact]
    public async Task A_gate_that_is_closed_while_its_claim_is_being_asked_stays_closed_whatever_the_claim_then_says()
    {
        var endpoint = new DaemonEndpoint("127.0.0.1", 18443);
        var gate = new DaemonGate(endpoint);
        var claim = new SlowClaim();
        gate.Hold(claim);

        var asking = gate.AdmitAsync(new Uri("http://127.0.0.1:18443/"));
        gate.Refuse(DaemonRefusal.ForeignListener(endpoint));     // the app looked again meanwhile and refused
        claim.Answer.SetResult(ClaimCheck.Holds);                 // the old claim's answer arrives late

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => asking);
        Assert.Equal(DaemonRefusalReason.ForeignListener, refused.Refusal.Reason);
    }

    [Fact]
    public async Task A_late_answer_of_a_claim_that_was_replaced_does_not_close_the_gate_for_the_new_one()
    {
        var endpoint = new DaemonEndpoint("127.0.0.1", 18443);
        var gate = new DaemonGate(endpoint);
        var old = new SlowClaim();
        gate.Hold(old);

        var asking = gate.AdmitAsync(new Uri("http://127.0.0.1:18443/"));
        gate.Hold(new ScriptedClaim(ClaimCheck.Holds));           // Retry started the node again
        old.Answer.SetResult(ClaimCheck.Broken(DaemonRefusal.NodeStopped(endpoint)));

        Assert.NotNull(await asking);                             // judged by the claim that is held now
        Assert.Null(gate.Refusal);
    }

    // ---- the button ----

    [Fact]
    public async Task The_Retry_button_shows_busy_and_a_second_click_while_it_runs_does_nothing()
    {
        using var ctx = new Bunit.TestContext();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retries = 0;
        var panel = ctx.RenderComponent<DaemonError>(p => p
            .Add(x => x.Message, "The wallet's node has stopped.")
            .Add(x => x.OnRetry, EventCallback.Factory.Create(this, () => { retries++; return running.Task; })));

        var first = panel.Find("button").ClickAsync(new());
        panel.WaitForAssertion(() => Assert.True(panel.Find("button").HasAttribute("disabled")));
        Assert.Contains("Retrying", panel.Find("button").TextContent);
        var second = panel.Find("button").ClickAsync(new());

        Assert.Equal(1, retries);

        running.SetResult();
        await Task.WhenAll(first, second);
        panel.WaitForAssertion(() => Assert.False(panel.Find("button").HasAttribute("disabled")));
        await panel.Find("button").ClickAsync(new());
        Assert.Equal(2, retries);                       // and it works again afterwards
    }

    private sealed class Page : DaemonAwareComponent
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "onclick", EventCallback.Factory.Create(this, RetryConnAsync));
            builder.CloseElement();
        }
    }

    private sealed class SlowRecovery : IDaemonRecovery
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Asked { get; private set; }
        public Task RecoverAsync() { Asked++; return Done.Task; }
        public bool NodeExpected => false;
    }

    [Fact]
    public async Task A_pages_Retry_that_is_still_running_is_not_started_a_second_time()
    {
        // For a page whose Retry is not the shared panel's button.
        using var app = new AppWiring("http://127.0.0.1:18443", null);
        using var ctx = new Bunit.TestContext();
        var recovery = new SlowRecovery();
        ctx.Services.AddSingleton<INodeRpc>(app.Rpc);
        ctx.Services.AddSingleton<IDaemonRecovery>(recovery);
        var page = ctx.RenderComponent<Page>();

        var first = page.Find("button").ClickAsync(new());
        var second = page.Find("button").ClickAsync(new());

        Assert.Equal(1, recovery.Asked);
        recovery.Done.SetResult();
        await Task.WhenAll(first, second);
    }
}

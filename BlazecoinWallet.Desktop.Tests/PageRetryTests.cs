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
/// Retry on a page after the wallet's node has died (review of 2026-12-23). The gate closes for
/// good when its claim breaks, and only the startup screen ever had the port looked at afresh:
/// a page's Retry asked again, was refused again, and the text around the refusal ("appears to
/// be offline ... close the wallet and open it again ... then click Retry") contradicted itself.
/// </summary>
public class PageRetryTests
{
    private static readonly DaemonEndpoint Endpoint = new("127.0.0.1", 18443);

    /// <summary>Counts the calls; what a page would have looked at afresh.</summary>
    private sealed class Manager(Action? onEnsure = null) : IDaemonProcessManager
    {
        public int Ensured { get; private set; }
        public bool WeStartedIt => false;
        public Task EnsureRunningAsync() { Ensured++; onEnsure?.Invoke(); return Task.CompletedTask; }
        public Task StopIfOwnedAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task With_the_gate_closed_Retry_has_the_port_looked_at_afresh()
    {
        var gate = new DaemonGate(Endpoint);
        gate.Refuse(DaemonRefusal.NodeStopped(Endpoint));
        var manager = new Manager();

        await new DaemonRecovery(gate, manager).RecoverAsync();

        Assert.Equal(1, manager.Ensured);
    }

    [Fact]
    public async Task A_gate_nobody_has_set_yet_counts_as_closed()
    {
        var manager = new Manager();

        await new DaemonRecovery(new DaemonGate(Endpoint), manager).RecoverAsync();

        Assert.Equal(1, manager.Ensured);
    }

    [Fact]
    public async Task With_the_gate_open_or_only_waiting_for_the_node_Retry_starts_nothing()
    {
        // Above all beside a node the user vouched for: the wallet must not launch one of its
        // own because the user's node was slow to answer.
        var vouched = new DaemonGate(Endpoint);
        vouched.Vouch();
        var ours = new DaemonGate(Endpoint);
        ours.Hold(new ScriptedClaim(ClaimCheck.Holds));
        var starting = new DaemonGate(Endpoint);
        starting.Hold(new ScriptedClaim(ClaimCheck.NotYet));
        var manager = new Manager();

        foreach (var gate in new[] { vouched, ours, starting })
        {
            Assert.Null(gate.Refusal);
            await new DaemonRecovery(gate, manager).RecoverAsync();
        }

        Assert.Equal(0, manager.Ensured);
    }

    [Fact]
    public async Task A_look_that_throws_leaves_the_page_to_ask_and_be_told_why()
    {
        var gate = new DaemonGate(Endpoint);
        var manager = new Manager(() => throw new InvalidOperationException("the look failed"));

        await new DaemonRecovery(gate, manager).RecoverAsync();   // does not throw

        Assert.NotNull(gate.Refusal);
    }

    [Fact]
    public void The_gate_says_why_it_is_closed_only_while_it_is()
    {
        var gate = new DaemonGate(Endpoint);
        Assert.Equal(DaemonRefusalReason.NotEstablished, gate.Refusal!.Reason);

        var claim = new ScriptedClaim(ClaimCheck.Holds);
        gate.Hold(claim);
        Assert.Null(gate.Refusal);

        // A claim that has broken is noticed when the next request is made, and stays noticed.
        claim.Answer = ClaimCheck.Broken(DaemonRefusal.NodeStopped(Endpoint));
        Assert.Null(gate.Refusal);
        Assert.Throws<DaemonNotOursException>(() => gate.Admit(new Uri("http://127.0.0.1:18443/")));
        Assert.Equal(DaemonRefusalReason.NodeStopped, gate.Refusal!.Reason);
    }

    // ---- what the page says ----

    [Fact]
    public void Every_refusal_is_shown_in_its_own_words_and_offers_only_what_works()
    {
        var stopped = DaemonRefusal.NodeStopped(Endpoint);

        Assert.IsAssignableFrom<RpcNotSentException>(new DaemonNotOursException(stopped));
        Assert.IsAssignableFrom<RpcNotSentException>(new DaemonNotReadyException(Endpoint));
        // Retry now starts the node again, so that is what the text says; it no longer sends the
        // user off to close the wallet while the panel around it says to click Retry.
        Assert.Contains("Click Retry to start it again", stopped.Message);
        Assert.DoesNotContain("Close the wallet", stopped.Message);
        Assert.Contains("is starting", new DaemonNotReadyException(Endpoint).Message);
    }

    [Fact]
    public async Task While_the_node_is_starting_the_page_says_so_and_not_that_it_is_offline()
    {
        var ports = new ScriptedPorts();
        var processes = new ScriptedProcesses();
        var started = DateTime.UtcNow;
        processes.Running(4242, started, FakeNode.Exe);
        using var app = new AppWiring("http://127.0.0.1:18443", null, exePath: FakeNode.Exe, ports: ports, processes: processes);
        app.Ownership.Launched(Synchronously.NoTicket(FakeNode.Exe), 4242, started, () => true);

        var message = await app.Rpc.CheckConnectionAsync();

        Assert.Equal("The wallet's Blazecoin node is starting and has not opened 127.0.0.1:18443 yet. Click Retry in a moment.", message);
        Assert.Equal(0, app.Wire.Sent);
    }

    // ---- a page, for real ----

    /// <summary>The smallest page there is on the shared base: the message, and a Retry button.</summary>
    private sealed class Page : DaemonAwareComponent
    {
        public int Reloaded { get; private set; }
        public string? Error => _connError;

        protected override Task OnDaemonReconnectedAsync() { Reloaded++; return Task.CompletedTask; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddContent(1, _connError);
            builder.CloseElement();
            builder.OpenElement(2, "button");
            builder.AddAttribute(3, "onclick", EventCallback.Factory.Create(this, RetryConnAsync));
            builder.AddContent(4, "Retry");
            builder.CloseElement();
        }
    }

    private static bool Running(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [WindowsFact]
    public async Task Retry_on_a_page_starts_the_wallets_node_again_after_it_died()
    {
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe);
        FakeNode.Configure(app.DataDir, port, "__cookie__:written-by-the-node-this-start");
        await app.Daemon.EnsureRunningAsync();
        using var ctx = new Bunit.TestContext();
        ctx.Services.AddSingleton<INodeRpc>(app.Rpc);
        ctx.Services.AddSingleton<IDaemonRecovery>(new DaemonRecovery(app.Gate, app.Daemon));
        var page = ctx.RenderComponent<Page>();

        // Up: Retry finds the node and reloads the page's data.
        await RetryUntilAsync(page, p => p.Instance.Error is null, "the node to come up");
        Assert.Equal(1, page.Instance.Reloaded);
        var firstNode = FakeNode.Pid(app.DataDir)!.Value;

        // The node dies. The next question is refused in the app, in the refusal's own words.
        FakeNode.Kill(app.DataDir);
        await FakeNode.WaitUntilAsync(() => !Running(firstNode), "the node to be gone");
        page.Find("button").Click();
        page.WaitForAssertion(() => Assert.Equal(DaemonRefusal.NodeStopped(app.Endpoint).Message, page.Instance.Error));

        // Retry again: the port is free, so the wallet's node is started afresh and the page comes back.
        await RetryUntilAsync(page, p => p.Instance.Error is null, "the node to be started again");

        Assert.Equal(2, page.Instance.Reloaded);
        Assert.NotEqual(firstNode, FakeNode.Pid(app.DataDir));
        Assert.True(app.Daemon.WeStartedIt);
    }

    private static async Task RetryUntilAsync(IRenderedComponent<Page> page, Func<IRenderedComponent<Page>, bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(40);
        while (true)
        {
            await page.Find("button").ClickAsync(new());
            if (done(page)) return;
            Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what + ": " + page.Instance.Error);
            await Task.Delay(100);
        }
    }
}

using System.Diagnostics;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Bunit;
using Microsoft.Extensions.Logging;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// The node the wallet starts itself. The wallet's real launch code starts a real process (the
/// stand-in node in FakeDaemon\, from Blazecoind:ExePath) that really listens on a loopback port,
/// and the operating system's own table is what says who owns that port. Having started a
/// process is not enough: the port must be answered by THAT process (bug-bounty report
/// 2026-12-23: something else can take the port in the moment between the wallet looking and its
/// node binding, and the node then exits or runs without RPC).
/// </summary>
public class LaunchedNodeTests
{
    private const string Fresh = "__cookie__:written-by-the-node-this-start";
    private const string Passphrase = "correct horse battery staple";

    private static AppWiring Window(int port, string? staleCookie = null, string? dataDir = null, string? recordDir = null, bool exe = true) =>
        new($"http://127.0.0.1:{port}", staleCookie, exePath: exe ? FakeNode.Exe : "", dataDir: dataDir, recordDir: recordDir);

    /// <summary>Waits the way the startup screen does: "not open yet" and a refused connection
    /// mean wait; a refusal by the gate is an answer and ends the wait (the test then fails on it).</summary>
    private static async Task<NetworkInfo?> WhenUpAsync(AppWiring app)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try { return await app.Rpc.GetNetworkInfoAsync(); }
            catch (HttpRequestException ex) when (ex is not DaemonNotOursException && DateTime.UtcNow < until) { await Task.Delay(50); }
        }
    }

    private static bool Running(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [WindowsFact]
    public async Task A_node_the_wallet_launched_is_talked_to_once_it_owns_the_port_and_not_before()
    {
        var port = TestPorts.Next();
        using var app = Window(port);   // a first start: no cookie file yet
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 2000);

        await app.Daemon.EnsureRunningAsync();

        Assert.True(app.Daemon.WeStartedIt);
        // Running, port not open yet: held back here, as the kind of failure the startup screen waits on.
        await Assert.ThrowsAsync<DaemonNotReadyException>(() => app.Rpc.GetNetworkInfoAsync());

        var info = await WhenUpAsync(app);
        await app.Rpc.UnlockWalletAsync(Passphrase, 60);

        Assert.Equal("/Blazecoin:2.2.1/", info!.SubVersion);
        var pid = FakeNode.Pid(app.DataDir)!.Value;
        // Every request it got carried the cookie it wrote on this start, and it is the one that got the passphrase.
        var requests = FakeNode.Requests(app.DataDir);
        Assert.All(requests, r => Assert.Equal(AppWiring.Basic(Fresh), r.Authorization));
        Assert.Contains(requests, r => r.Method == "walletpassphrase" && r.Body.Contains(Passphrase));
        // The window left a record a second window can check.
        using (var node = Process.GetProcessById(pid))
            Assert.Equal(new DaemonOwnerRecord(pid, node.StartTime.ToUniversalTime().Ticks, port, app.DataDir), app.Records.Read(port));

        await app.Daemon.StopIfOwnedAsync();

        Assert.False(Running(pid));
        Assert.Null(app.Records.Read(port));   // and took it away with the node
    }

    [WindowsFact]
    public async Task A_stale_cookie_from_the_last_run_is_not_what_reaches_the_new_node()
    {
        var port = TestPorts.Next();
        using var app = Window(port, staleCookie: "__cookie__:left-by-a-run-that-crashed");
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 300);

        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);

        // The stand-in answers 401 to anything but the cookie it wrote; nothing was sent before it had bound and written it.
        Assert.All(FakeNode.Requests(app.DataDir), r => Assert.Equal(AppWiring.Basic(Fresh), r.Authorization));
    }

    [WindowsFact]
    public async Task A_node_that_writes_no_cookie_is_talked_to_without_a_credential()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, cookie: null);

        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);

        Assert.All(FakeNode.Requests(app.DataDir), r => Assert.Null(r.Authorization));
    }

    [WindowsFact]
    public async Task The_startup_screen_waits_for_the_launched_node_and_then_shows_the_wallet()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 500);
        using var ctx = new Bunit.TestContext();

        var screen = ForeignListenerTests.StartupScreen(ctx, app);
        screen.WaitForAssertion(() => Assert.NotEmpty(screen.FindAll("#app")), TimeSpan.FromSeconds(40));

        Assert.Equal("Primary", app.Wallets.Active);
        Assert.DoesNotContain("has not sent it anything", screen.Markup);
    }

    [WindowsFact]
    public async Task Asking_again_while_the_launched_node_runs_starts_no_second_node_and_keeps_it_ours()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh);
        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);
        var pid = FakeNode.Pid(app.DataDir);

        await app.Daemon.EnsureRunningAsync();

        Assert.True(app.Daemon.WeStartedIt);   // still this window's to stop
        Assert.Equal(pid, FakeNode.Pid(app.DataDir));
        Assert.NotNull(await app.Rpc.GetNetworkInfoAsync());
        Assert.DoesNotContain(app.Log.Lines, l => l.Level == LogLevel.Warning);
    }

    // ---- the port is taken in the moment between the wallet looking and its node binding ----

    [WindowsTheory]
    [InlineData("exit", DaemonRefusalReason.NodeStopped)]   // the node gives up, as blazecoind does when it cannot bind
    [InlineData("stay", DaemonRefusalReason.PortTaken)]     // the node keeps running without its RPC port
    public async Task Something_that_takes_the_port_before_the_launched_node_binds_is_sent_nothing(string nodeDoes, DaemonRefusalReason reason)
    {
        var port = TestPorts.Next();
        using var app = Window(port, staleCookie: "__cookie__:left-by-the-last-run");
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 2500, onBindFail: nodeDoes);

        await app.Daemon.EnsureRunningAsync();          // the port was free: the node is launched
        using var squatter = new ByteSink(port);        // ...and loses the port before it binds
        Assert.True(app.Daemon.WeStartedIt);
        await FakeNode.WaitUntilAsync(() => FakeNode.BindFailed(app.DataDir), "the node to find its port taken");
        var pid = FakeNode.Pid(app.DataDir)!.Value;
        if (nodeDoes == "exit") await FakeNode.WaitUntilAsync(() => !Running(pid), "the node to exit");

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());
        await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.UnlockWalletAsync(Passphrase, 60));

        Assert.Equal(reason, refused.Refusal.Reason);
        Assert.Equal(0, app.Wire.Sent);             // nothing was handed on towards the wire at any point
        Assert.Equal(0, squatter.BytesReceived);
        Assert.Empty(FakeNode.Requests(app.DataDir));
    }

    [WindowsFact]
    public async Task The_startup_screen_shows_the_refusal_when_the_launched_node_lost_its_port()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 2500, onBindFail: "stay");
        using var ctx = new Bunit.TestContext();

        var screen = ForeignListenerTests.StartupScreen(ctx, app);
        await FakeNode.WaitUntilAsync(() => FakeNode.Pid(app.DataDir) is not null, "the node to be launched");
        using var squatter = new ByteSink(port);
        screen.WaitForAssertion(() => Assert.Contains("Another program is using the wallet's port", screen.Markup), TimeSpan.FromSeconds(40));

        Assert.Contains("has not sent it anything", screen.Markup);
        Assert.Empty(screen.FindAll("#app"));
        Assert.Equal(0, squatter.BytesReceived);
    }

    // ---- afterwards ----

    [WindowsFact]
    public async Task When_the_launched_node_dies_whatever_takes_its_port_next_is_sent_nothing()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh);
        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);
        var before = FakeNode.Requests(app.DataDir).Count;
        var sentBefore = app.Wire.Sent;

        FakeNode.Kill(app.DataDir);                 // the node crashes: its cookie file stays behind
        using var squatter = new ByteSink(port);

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.UnlockWalletAsync(Passphrase, 60));

        Assert.Equal(DaemonRefusalReason.NodeStopped, refused.Refusal.Reason);
        Assert.Equal(sentBefore, app.Wire.Sent);    // nothing more was handed on towards the wire
        Assert.Equal(0, squatter.BytesReceived);
        Assert.Equal(before, FakeNode.Requests(app.DataDir).Count);
    }

    [Fact]
    public async Task Nothing_is_launched_when_something_already_holds_the_port()
    {
        var port = TestPorts.Next();
        using var squatter = new ByteSink(port);
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh);

        await app.Daemon.EnsureRunningAsync();

        // The launch, had there been one, is made and logged before EnsureRunningAsync returns.
        Assert.False(app.Daemon.WeStartedIt);
        Assert.DoesNotContain(app.Log.Lines, l => l.Message.StartsWith("Launched blazecoind"));
        Assert.Contains(app.Log.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("did not start"));
        Assert.Null(app.Records.Read(port));
    }

    [Fact]
    public async Task With_nothing_listening_and_no_blazecoind_to_start_the_wallet_says_so_and_talks_to_whatever_turns_up_later_not_at_all()
    {
        var port = TestPorts.Next();
        using var app = Window(port, staleCookie: "__cookie__:left-by-the-last-run", exe: false);

        await app.Daemon.EnsureRunningAsync();
        using var later = new ByteSink(port);       // something starts listening afterwards

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());

        Assert.Equal(DaemonRefusalReason.NoNodeToStart, refused.Refusal.Reason);
        Assert.Contains("--externaldaemon=1", refused.Refusal.Hint);
        Assert.Equal(0, app.Wire.Sent);
        Assert.Equal(0, later.BytesReceived);
    }

    [Fact]
    public async Task A_node_address_on_another_computer_is_never_ours_and_is_not_even_connected_to()
    {
        // 192.0.2.0/24 is reserved for documentation. Nothing is sent there by this test either
        // way: the wiring's probe makes no connection that leaves this computer, it only counts.
        using var app = new AppWiring("http://192.0.2.10:18443", "__cookie__:left-by-the-last-run", exePath: FakeNode.Exe);

        await app.Daemon.EnsureRunningAsync();
        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());

        Assert.Equal(DaemonRefusalReason.NotOnThisComputer, refused.Refusal.Reason);
        Assert.Equal(0, app.Probe.Asked);           // not even asked whether anything accepts a connection there
        Assert.Equal(0, app.Wire.Sent);
        Assert.False(app.Daemon.WeStartedIt);
        Assert.Null(FakeNode.Pid(app.DataDir));
    }

    // ---- a platform that cannot say who owns a port ----

    [Fact]
    public async Task Where_the_platform_cannot_say_who_owns_the_port_a_launched_node_is_ours_once_it_has_written_a_fresh_cookie()
    {
        // The weaker evidence, for the node this window launched only: the port was free before
        // the launch, the process is alive, and it has written a new cookie since (which a node
        // does once its RPC server is bound). A cookie left by an earlier run is not that.
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", "__cookie__:left-by-the-last-run", exePath: FakeNode.Exe, ports: new NoListeningPortInspector());
        FakeNode.Configure(app.DataDir, port, Fresh, bindDelayMs: 2000);

        await app.Daemon.EnsureRunningAsync();

        await Assert.ThrowsAsync<DaemonNotReadyException>(() => app.Rpc.GetNetworkInfoAsync());
        Assert.NotNull(await WhenUpAsync(app));
        Assert.All(FakeNode.Requests(app.DataDir), r => Assert.Equal(AppWiring.Basic(Fresh), r.Authorization));
    }

    [Fact]
    public async Task Where_the_platform_cannot_say_and_the_node_writes_no_cookie_there_is_no_evidence_and_the_wallet_refuses()
    {
        // With rpcuser/rpcpassword configured the node writes no cookie. Unknown is not "ours".
        var port = TestPorts.Next();
        using var app = new AppWiring($"http://127.0.0.1:{port}", cookie: null, rpcUser: "blzrpc", rpcPassword: "a-long-lived-password",
            exePath: FakeNode.Exe, ports: new NoListeningPortInspector());
        FakeNode.Configure(app.DataDir, port, cookie: null);

        await app.Daemon.EnsureRunningAsync();
        // Wait until the node really is listening (a connection is accepted), not for a length of time.
        var accepts = new TcpProbe();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!await accepts.AcceptsAsync("127.0.0.1", port)) Assert.True(DateTime.UtcNow < until, "the node never opened its port");

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());

        Assert.Equal(DaemonRefusalReason.CannotVerify, refused.Refusal.Reason);
        Assert.Contains("--externaldaemon=1", refused.Refusal.Hint);
        Assert.Empty(FakeNode.Requests(app.DataDir));
    }

    // ---- two windows, for real ----

    [WindowsFact]
    public async Task A_second_window_uses_the_first_windows_node_through_its_record_and_stops_when_that_node_does()
    {
        var port = TestPorts.Next();
        var shared = AppWiring.NewFolder("r23-two-windows-");
        try
        {
            using var first = Window(port, dataDir: Path.Combine(shared, "datadir"), recordDir: Path.Combine(shared, "records"));
            Directory.CreateDirectory(first.DataDir);
            FakeNode.Configure(first.DataDir, port, Fresh);
            await first.Daemon.EnsureRunningAsync();
            await WhenUpAsync(first);
            var pid = FakeNode.Pid(first.DataDir)!.Value;

            using var second = Window(port, dataDir: first.DataDir, recordDir: first.RecordDir);
            await second.Daemon.EnsureRunningAsync();

            Assert.NotNull(await second.Rpc.GetNetworkInfoAsync());
            Assert.False(second.Daemon.WeStartedIt);        // closing the second window leaves the node running
            await second.Daemon.StopIfOwnedAsync();
            Assert.True(Running(pid));
            Assert.Equal(pid, FakeNode.Pid(first.DataDir)); // and it launched none of its own

            await first.Daemon.StopIfOwnedAsync();          // the first window closes: it stops its node

            Assert.False(Running(pid));
            var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => second.Rpc.GetNetworkInfoAsync());
            Assert.Equal(DaemonRefusalReason.NodeStopped, refused.Refusal.Reason);
        }
        finally
        {
            FakeNode.Kill(Path.Combine(shared, "datadir"));
            try { Directory.Delete(shared, recursive: true); } catch { /* best effort */ }
        }
    }

    [WindowsFact]
    public async Task A_left_over_record_of_a_node_that_is_gone_is_cleared_and_the_wallet_starts_its_own()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh);
        // A harmless child of this test's own, already exited: its id names no running process.
        using var gone = Process.Start(new ProcessStartInfo("dotnet", "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        gone.StandardOutput.ReadToEnd();
        gone.WaitForExit();
        app.Records.Write(new DaemonOwnerRecord(gone.Id, gone.StartTime.ToUniversalTime().Ticks, port, app.DataDir));

        await app.Daemon.EnsureRunningAsync();
        await WhenUpAsync(app);

        Assert.True(app.Daemon.WeStartedIt);
        Assert.Equal(FakeNode.Pid(app.DataDir), app.Records.Read(port)!.Pid);   // the record is now this window's own
        Assert.Contains(app.OwnershipLog.Lines, l => l.Message.Contains("Removed a left-over node record"));
    }

    [WindowsFact]
    public async Task Retry_on_the_refusal_screen_starts_the_wallets_own_node_once_the_other_program_is_gone()
    {
        var port = TestPorts.Next();
        using var app = Window(port);
        FakeNode.Configure(app.DataDir, port, Fresh);
        using var ctx = new Bunit.TestContext();
        var squatter = new ByteSink(port);
        try
        {
            var screen = ForeignListenerTests.StartupScreen(ctx, app);
            screen.WaitForAssertion(() => Assert.Contains("has not sent it anything", screen.Markup), TimeSpan.FromSeconds(20));
            Assert.Null(FakeNode.Pid(app.DataDir));

            squatter.Dispose();                     // the user closes the other program
            screen.Find("button").Click();          // Retry

            screen.WaitForAssertion(() => Assert.NotEmpty(screen.FindAll("#app")), TimeSpan.FromSeconds(40));
            Assert.True(app.Daemon.WeStartedIt);
            Assert.Equal(0, squatter.BytesReceived);
        }
        finally { squatter.Dispose(); }
    }
}

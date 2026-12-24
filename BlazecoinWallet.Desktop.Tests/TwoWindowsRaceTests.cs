using System.Diagnostics;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Bunit;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Two windows of the wallet opened at almost the same moment (review of 2026-12-23). Each looked,
/// found the port free and no record, and launched a node; the second node's record replaced the
/// first's, the second node then exited on the data folder's lock, its record was removed as left
/// over, and for as long as the first node lived every later window found a listener with no
/// record and refused it. The look and the launch are now one step across the windows of a user,
/// a living node's record is never replaced, and a recorded node that has not opened its port yet
/// is waited for.
/// </summary>
public class TwoWindowsRaceTests : IDisposable
{
    private const string Cookie = "__cookie__:5f1c0de5ecre7c00k1e";
    private readonly string _shared = AppWiring.NewFolder("r23-race-");
    private readonly ScriptedPorts _ports = new();
    private readonly ScriptedProcesses _processes = new();
    private readonly List<AppWiring> _windows = [];
    private readonly int _port = TestPorts.Next();
    private int _nextPid = 7000;

    public void Dispose()
    {
        foreach (var window in _windows) window.Dispose();
        try { Directory.Delete(_shared, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A window of the same user: same data folder, same folder of records.</summary>
    private AppWiring Window(TimeSpan? lockWait = null)
    {
        var dataDir = Path.Combine(_shared, "datadir");
        Directory.CreateDirectory(dataDir);
        var window = new AppWiring($"http://127.0.0.1:{_port}", Cookie, exePath: FakeNode.Exe,
            dataDir: dataDir, recordDir: Path.Combine(_shared, "records"), ports: _ports, processes: _processes, lockWait: lockWait);
        _windows.Add(window);
        return window;
    }

    /// <summary>What the process manager does with the ownership part, with the launch itself
    /// played: a new process id that the scripted system then knows as this wallet's blazecoind.</summary>
    private async Task<(DaemonStartKind Kind, int? Pid)> OpenAsync(AppWiring window)
    {
        var decision = await window.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        if (decision.Kind != DaemonStartKind.Launch) return (decision.Kind, null);
        var pid = Interlocked.Increment(ref _nextPid);
        var started = DateTime.UtcNow;
        _processes.Running(pid, started, FakeNode.Exe);
        window.Ownership.Launched(decision.Ticket!, pid, started, () => _processes.Alive(pid));
        return (DaemonStartKind.Launch, pid);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public async Task Windows_opened_at_the_same_moment_launch_one_node_between_them_and_the_others_use_it(int count)
    {
        var windows = Enumerable.Range(0, count).Select(_ => Window()).ToList();
        using var together = new Barrier(count);

        var outcomes = await Task.WhenAll(windows.Select(w => Task.Run(() =>
        {
            together.SignalAndWait();
            return OpenAsync(w);
        })));

        var launched = Assert.Single(outcomes, o => o.Kind == DaemonStartKind.Launch);
        Assert.All(outcomes.Where(o => o != launched), o => Assert.Equal(DaemonStartKind.UseExisting, o.Kind));
        // The one record is the launched node's, and it is still there for the next window.
        Assert.Equal(launched.Pid, windows[0].Records.Read(_port)!.Pid);

        // Once that node has opened its port, every window talks to it: none was left refusing.
        _ports.OwnedBy(launched.Pid!.Value);
        Assert.All(windows, w => Assert.NotNull(w.Gate.Admit(new Uri($"http://127.0.0.1:{_port}/"))));
        Assert.Equal(DaemonStartKind.UseExisting, (await OpenAsync(Window())).Kind);   // and a window opened later
    }

    [Fact]
    public async Task A_recorded_node_whose_program_cannot_be_read_in_its_first_moments_is_waited_for_not_doubled()
    {
        // Just after a process starts, the system may not yet say which program it runs.
        var first = Window();
        var started = DateTime.UtcNow.AddSeconds(-1);
        _processes.Running(7001, started, imagePath: null);
        first.Records.Write(new DaemonOwnerRecord(7001, started.Ticks, _port, first.DataDir));
        var second = Window();

        var decision = await second.Ownership.BeforeLaunchAsync(FakeNode.Exe);

        Assert.Equal(DaemonStartKind.UseExisting, decision.Kind);
        Assert.Equal(7001, second.Records.Read(_port)!.Pid);
        var node = new Uri($"http://127.0.0.1:{_port}/");
        var waiting = Assert.Throws<DaemonNotReadyException>(() => second.Gate.Admit(node));   // nothing is sent on a guess
        // It says whose node it is waiting for, and does not claim to know that it is starting:
        // it may as well be the node of a window just closed, on its way out (second review of 2026-12-23).
        Assert.Contains("another window", waiting.Message);
        Assert.Contains("shutting down", waiting.Message);

        _processes.Running(7001, started, FakeNode.Exe);    // now it can be read
        Assert.Throws<DaemonNotReadyException>(() => second.Gate.Admit(node));   // ours, port not open yet
        _ports.OwnedBy(7001);
        Assert.NotNull(second.Gate.Admit(node));
    }

    // ---- waiting for another window's node has an end (second review of 2026-12-23) ----

    private AppWiring WindowWith(TimeProvider clock)
    {
        var dataDir = Path.Combine(_shared, "datadir");
        Directory.CreateDirectory(dataDir);
        var window = new AppWiring($"http://127.0.0.1:{_port}", Cookie, exePath: FakeNode.Exe,
            dataDir: dataDir, recordDir: Path.Combine(_shared, "records"), ports: _ports, processes: _processes, clock: clock);
        _windows.Add(window);
        return window;
    }

    [Fact]
    public async Task A_recorded_node_that_is_running_but_never_answers_is_waited_for_a_few_minutes_and_then_refused_with_what_to_do()
    {
        // The node of a window just closed, still flushing: alive, this wallet's, its port closed for good.
        var clock = new ManualClock();
        var started = DateTime.UtcNow.AddHours(-1);
        _processes.Running(7001, started, FakeNode.Exe);
        var window = WindowWith(clock);
        window.Records.Write(new DaemonOwnerRecord(7001, started.Ticks, _port, window.DataDir));
        var node = new Uri($"http://127.0.0.1:{_port}/");
        Assert.Equal(DaemonStartKind.UseExisting, (await window.Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);

        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));
        clock.Advance(RecordedNodeClaim.WaitFor - TimeSpan.FromSeconds(1));
        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));
        Assert.Null(window.Gate.Refusal);                       // still only waiting

        clock.Advance(TimeSpan.FromSeconds(2));
        var refused = Assert.Throws<DaemonNotOursException>(() => window.Gate.Admit(node));

        Assert.Equal(DaemonRefusalReason.SiblingNodeSilent, refused.Refusal.Reason);
        Assert.Contains("another window", refused.Message);
        Assert.Contains("shutting down", refused.Message);
        Assert.Contains("wait for it to finish, or end it", refused.Message);
        Assert.Contains("click Retry", refused.Message);
        Assert.Contains("has not sent it anything", refused.Message);
        Assert.True(RecordedNodeClaim.WaitFor >= TimeSpan.FromMinutes(2) && RecordedNodeClaim.WaitFor <= TimeSpan.FromMinutes(5));

        // Retry looks at everything afresh. The node is still there: it is waited for again, anew...
        Assert.NotNull(window.Gate.Refusal);
        Assert.Equal(DaemonStartKind.UseExisting, (await window.Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);
        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));
        // ...and once it has exited, Retry starts the wallet's node.
        _processes.Dies(7001);
        var gone = Assert.Throws<DaemonNotOursException>(() => window.Gate.Admit(node));
        Assert.Equal(DaemonRefusalReason.NodeStopped, gone.Refusal.Reason);
        Assert.Equal(DaemonStartKind.Launch, (await OpenAsync(window)).Kind);
    }

    [Fact]
    public async Task The_wait_is_counted_over_one_silence_not_over_the_whole_time_the_node_is_used()
    {
        var clock = new ManualClock();
        var started = DateTime.UtcNow.AddHours(-1);
        _processes.Running(7001, started, FakeNode.Exe);
        var window = WindowWith(clock);
        window.Records.Write(new DaemonOwnerRecord(7001, started.Ticks, _port, window.DataDir));
        var node = new Uri($"http://127.0.0.1:{_port}/");
        await window.Ownership.BeforeLaunchAsync(FakeNode.Exe);

        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));
        clock.Advance(RecordedNodeClaim.WaitFor - TimeSpan.FromSeconds(10));
        _ports.OwnedBy(7001);                                   // it opens its port: used for a long while
        Assert.NotNull(window.Gate.Admit(node));
        clock.Advance(TimeSpan.FromHours(3));
        Assert.NotNull(window.Gate.Admit(node));

        _ports.Listeners = [];                                  // then it closes the port, on its way out
        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));
        clock.Advance(RecordedNodeClaim.WaitFor - TimeSpan.FromSeconds(10));
        Assert.Throws<DaemonNotReadyException>(() => window.Gate.Admit(node));   // a new silence, counted from its own start
    }

    [Fact]
    public void The_startup_screen_says_it_is_waiting_for_another_windows_node_not_that_a_block_index_is_loading()
    {
        var started = DateTime.UtcNow.AddHours(-1);
        _processes.Running(7001, started, FakeNode.Exe);
        var window = Window();
        window.Records.Write(new DaemonOwnerRecord(7001, started.Ticks, _port, window.DataDir));
        using var ctx = new Bunit.TestContext();

        var screen = ForeignListenerTests.StartupScreen(ctx, window);
        screen.WaitForAssertion(() => Assert.Contains("another window of this wallet started", screen.Markup), TimeSpan.FromSeconds(30));

        Assert.Contains("Waiting for the wallet", screen.Markup);
        Assert.Contains("shutting down", screen.Markup);
        Assert.DoesNotContain("Loading block index", screen.Markup);
        Assert.DoesNotContain("Click Retry", screen.Markup);    // there is no Retry on that screen
        Assert.Equal(0, window.Wire.Sent);
    }

    [Fact]
    public async Task A_recorded_process_that_turns_out_not_to_be_the_wallets_node_is_refused_once_something_listens()
    {
        var first = Window();
        var started = DateTime.UtcNow.AddSeconds(-1);
        _processes.Running(7001, started, imagePath: null);
        first.Records.Write(new DaemonOwnerRecord(7001, started.Ticks, _port, first.DataDir));
        var second = Window();
        Assert.Equal(DaemonStartKind.UseExisting, (await second.Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);

        _processes.Running(7001, started, Path.Combine(Path.GetTempPath(), "something-else", "blazecoind.exe"));
        _ports.OwnedBy(7001);

        var refused = Assert.Throws<DaemonNotOursException>(() => second.Gate.Admit(new Uri($"http://127.0.0.1:{_port}/")));
        Assert.Equal(DaemonRefusalReason.ForeignListener, refused.Refusal.Reason);
    }

    [Fact]
    public async Task A_record_whose_process_id_now_belongs_to_a_process_that_cannot_be_examined_does_not_stop_the_wallet_starting_its_node()
    {
        // After a restart of the computer an old record's id can belong to some system process.
        // That is not a node to wait for.
        var window = Window();
        _processes.Running(4, startedUtc: null, imagePath: null);
        window.Records.Write(new DaemonOwnerRecord(4, DateTime.UtcNow.AddDays(-2).Ticks, _port, window.DataDir));

        Assert.Equal(DaemonStartKind.Launch, (await window.Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);
    }

    [Fact]
    public async Task Launching_never_replaces_the_record_of_a_living_node_of_this_wallet()
    {
        // A window that has looked, was told to launch, and is slow about it...
        var slow = Window();
        var slowLook = await slow.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.Equal(DaemonStartKind.Launch, slowLook.Kind);
        // ...while another window stops waiting for it, looks, launches and records its node.
        var first = Window(lockWait: TimeSpan.FromMilliseconds(300));
        var (kind, firstPid) = await OpenAsync(first);
        Assert.Equal(DaemonStartKind.Launch, kind);
        var record = first.Records.Read(_port);
        // Now the slow window's launch arrives.
        var second = slow;
        _processes.Running(7999, DateTime.UtcNow, FakeNode.Exe);
        second.Ownership.Launched(slowLook.Ticket!, 7999, DateTime.UtcNow, () => _processes.Alive(7999));

        Assert.Equal(firstPid, record!.Pid);
        Assert.Equal(record, second.Records.Read(_port));

        // Its own node exits on the data folder's lock; the first node's record is still there,
        // so the next look finds the first node and uses it.
        _processes.Dies(7999);
        second.Ownership.Stopped();
        Assert.Equal(record, second.Records.Read(_port));
        Assert.Equal(DaemonStartKind.UseExisting, (await second.Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);
    }

    [Fact]
    public async Task The_lock_is_held_from_a_look_that_says_launch_until_the_launch_is_reported_and_not_otherwise()
    {
        var records = Path.Combine(_shared, "records");
        async Task<bool> FreeAsync()
        {
            using var taken = await new FileDaemonLaunchLock(records, TimeSpan.Zero).AcquireAsync(_port);
            return taken is not null;
        }

        var window = Window();
        var look = await window.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.Equal(DaemonStartKind.Launch, look.Kind);
        Assert.False(await FreeAsync());                 // no other window can look now
        _processes.Running(7001, DateTime.UtcNow, FakeNode.Exe);
        window.Ownership.Launched(look.Ticket!, 7001, DateTime.UtcNow, () => _processes.Alive(7001));
        Assert.True(await FreeAsync());                  // the node is recorded: the next window may look

        // A look that ends in using a sibling's node, or in a refusal, keeps nothing.
        Assert.Equal(DaemonStartKind.UseExisting, (await Window().Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);
        Assert.True(await FreeAsync());
        _processes.Dies(7001);
        _ports.OwnedBy(6666);
        using (new ByteSink(_port))
            Assert.Equal(DaemonStartKind.Refuse, (await Window().Ownership.BeforeLaunchAsync(FakeNode.Exe)).Kind);
        Assert.True(await FreeAsync());

        // And a launch that came to nothing lets go as well.
        _ports.Listeners = [];
        var unlucky = Window();
        var unluckyLook = await unlucky.Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.Equal(DaemonStartKind.Launch, unluckyLook.Kind);
        Assert.False(await FreeAsync());
        unlucky.Ownership.NothingLaunched(unluckyLook.Ticket!);
        Assert.True(await FreeAsync());

        // A ticket that is simply given up (the launch threw before it could be reported) lets go too.
        var abandoned = await Window().Ownership.BeforeLaunchAsync(FakeNode.Exe);
        Assert.False(await FreeAsync());
        abandoned.Ticket!.Dispose();
        abandoned.Ticket.Dispose();
        Assert.True(await FreeAsync());
    }

    [Fact]
    public async Task A_record_of_a_node_that_is_gone_is_replaced()
    {
        var first = Window();
        var (_, firstPid) = await OpenAsync(first);
        _processes.Dies(firstPid!.Value);

        var second = Window();
        var (kind, secondPid) = await OpenAsync(second);

        Assert.Equal(DaemonStartKind.Launch, kind);
        Assert.Equal(secondPid, second.Records.Read(_port)!.Pid);
    }
}

/// <summary>The per-port lock by itself.</summary>
public class DaemonLaunchLockTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppWiring.NewFolder("r23-lock-"), "made-on-first-use");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_dir)!, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task A_second_window_waits_for_the_first_to_let_go()
    {
        var first = await new FileDaemonLaunchLock(_dir).AcquireAsync(18443);
        Assert.NotNull(first);

        var second = new FileDaemonLaunchLock(_dir, TimeSpan.FromSeconds(60)).AcquireAsync(18443);
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(400)));   // still waiting

        first.Dispose();
        using var got = await second;
        Assert.NotNull(got);
    }

    [Fact]
    public async Task A_window_that_is_too_slow_is_not_waited_for_for_ever()
    {
        using var held = await new FileDaemonLaunchLock(_dir).AcquireAsync(18443);

        Assert.Null(await new FileDaemonLaunchLock(_dir, TimeSpan.FromMilliseconds(200)).AcquireAsync(18443));
    }

    [Fact]
    public async Task A_lock_file_left_by_a_window_that_is_gone_blocks_nobody()
    {
        // What a crashed window leaves is the file, not the hold on it: the system drops that with the process.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "node-owner-18443.lock"), "");

        using var got = await new FileDaemonLaunchLock(_dir, TimeSpan.Zero).AcquireAsync(18443);

        Assert.NotNull(got);
    }

    [Fact]
    public async Task Each_port_has_its_own_lock_and_with_nowhere_to_keep_one_there_is_none()
    {
        using var one = await new FileDaemonLaunchLock(_dir).AcquireAsync(18443);
        using var other = await new FileDaemonLaunchLock(_dir, TimeSpan.Zero).AcquireAsync(18444);

        Assert.NotNull(other);
        Assert.Null(await new FileDaemonLaunchLock(null).AcquireAsync(18443));
    }
}

/// <summary>The same, with the wallet's real launch code and real processes.</summary>
public class TwoWindowsRaceForRealTests
{
    [WindowsFact]
    public async Task Two_windows_opened_together_start_one_real_node_and_both_talk_to_it()
    {
        var port = TestPorts.Next();
        var shared = AppWiring.NewFolder("r23-race-real-");
        var dataDir = Path.Combine(shared, "datadir");
        Directory.CreateDirectory(dataDir);
        try
        {
            using var first = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe, dataDir: dataDir, recordDir: Path.Combine(shared, "records"));
            using var second = new AppWiring($"http://127.0.0.1:{port}", null, exePath: FakeNode.Exe, dataDir: dataDir, recordDir: Path.Combine(shared, "records"));
            FakeNode.Configure(dataDir, port, "__cookie__:written-by-the-node-this-start", bindDelayMs: 1500);

            await Task.WhenAll(Task.Run(() => first.Daemon.EnsureRunningAsync()), Task.Run(() => second.Daemon.EnsureRunningAsync()));

            // One of them started the node; the other did not start a second.
            Assert.Single(new[] { first, second }, w => w.Daemon.WeStartedIt);
            Assert.Equal(1, new[] { first, second }.Sum(w => w.Log.Lines.Count(l => l.Message.StartsWith("Launched blazecoind"))));
            foreach (var window in new[] { first, second })
            {
                var until = DateTime.UtcNow.AddSeconds(30);
                while (true)
                {
                    try { Assert.NotNull(await window.Rpc.GetNetworkInfoAsync()); break; }
                    catch (HttpRequestException ex) when (ex is not DaemonNotOursException && DateTime.UtcNow < until) { await Task.Delay(50); }
                }
            }
            Assert.Equal(FakeNode.Pid(dataDir), first.Records.Read(port)!.Pid);
        }
        finally
        {
            FakeNode.Kill(dataDir);
            try { Directory.Delete(shared, recursive: true); } catch { /* best effort */ }
        }
    }
}

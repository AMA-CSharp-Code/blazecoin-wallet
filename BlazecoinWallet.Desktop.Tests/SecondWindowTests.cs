using System.Diagnostics;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Maui.Services.Ownership;
using Microsoft.Extensions.Logging;
using static BlazecoinWallet.Desktop.Tests.LoopbackListener;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// A second window of the wallet, opened by the same user while the first window's node is
/// running. It did not start that node, so it may use it only on evidence: the record the first
/// window left, checked field by field against the live process, and the operating system's word
/// that this process owns the port (bug-bounty report 2026-12-23). A record that does not stand
/// up is the same as no record: the listener is refused and sent nothing.
/// </summary>
public class SecondWindowTests
{
    private const string Cookie = "__cookie__:5f1c0de5ecre7c00k1e";
    private const int NodePid = 4242, OtherPid = 6666;
    private static readonly DateTime Started = new(2026, 12, 23, 9, 30, 0, DateTimeKind.Utc);

    private static (int, string) Node(Seen r) => r.Method switch
    {
        "getnetworkinfo" => Ok("{\"version\":2020100,\"subversion\":\"/Blazecoin:2.2.1/\",\"protocolversion\":70016,\"connections\":8}"),
        "listwallets" => Ok("[\"Primary\"]"),
        _ => Ok("null"),
    };

    /// <summary>The honest case, with every part of it open to a test to spoil: the first
    /// window's node is process 4242, started at <see cref="Started"/>, running this wallet's
    /// blazecoind, and it is what listens on the port.</summary>
    private sealed class Scene : IDisposable
    {
        public LoopbackListener Listener { get; } = new(Node);
        public ScriptedPorts Ports { get; } = new();
        public ScriptedProcesses Processes { get; } = new();
        public AppWiring App { get; }
        public string Exe { get; } = FakeNode.Exe;   // any real file: with the port taken nothing is ever launched

        public Scene(bool exeKnown = true)
        {
            Ports.OwnedBy(NodePid);
            Processes.Running(NodePid, Started, Exe);
            App = new AppWiring(Listener.Url, Cookie, exePath: exeKnown ? Exe : "", ports: Ports, processes: Processes);
        }

        public DaemonOwnerRecord HonestRecord => new(NodePid, Started.Ticks, Listener.Port, App.DataDir);

        public async Task<DaemonNotOursException> RefusedAsync()
        {
            await App.Daemon.EnsureRunningAsync();
            var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => App.Rpc.GetNetworkInfoAsync());
            await Assert.ThrowsAsync<DaemonNotOursException>(() => App.Rpc.UnlockWalletAsync("correct horse battery staple", 60));
            Assert.Empty(Listener.Requests);
            Assert.False(App.Daemon.WeStartedIt);
            Assert.Null(FakeNode.Pid(App.DataDir));   // and nothing was launched
            return refused;
        }

        public void Dispose()
        {
            App.Dispose();
            Listener.Dispose();
        }
    }

    [Fact]
    public async Task A_record_that_matches_the_live_process_and_the_ports_owner_is_accepted()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);

        await scene.App.Daemon.EnsureRunningAsync();
        var info = await scene.App.Rpc.GetNetworkInfoAsync();

        Assert.Equal("/Blazecoin:2.2.1/", info!.SubVersion);
        Assert.Equal(AppWiring.Basic(Cookie), Assert.Single(scene.Listener.Requests).Authorization);
        // Not this window's to stop, and the first window's record is left as it is.
        Assert.False(scene.App.Daemon.WeStartedIt);
        Assert.Equal(scene.HonestRecord, scene.App.Records.Read(scene.Listener.Port));
        Assert.Contains(scene.App.Log.Lines, l => l.Level == LogLevel.Information && l.Message.Contains("another window of this wallet"));
    }

    [Fact]
    public async Task With_no_record_at_all_the_listener_is_refused()
    {
        using var scene = new Scene();

        var refused = await scene.RefusedAsync();

        Assert.Equal(DaemonRefusalReason.ForeignListener, refused.Refusal.Reason);
    }

    [Fact]
    public async Task A_record_naming_a_process_that_does_not_own_the_port_is_refused()
    {
        // The record is true as far as it goes (a real node of this wallet's, alive), but what
        // listens on the port is another process.
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        scene.Ports.OwnedBy(OtherPid);

        var refused = await scene.RefusedAsync();

        Assert.Equal(DaemonRefusalReason.ForeignListener, refused.Refusal.Reason);
        Assert.Equal(scene.HonestRecord, scene.App.Records.Read(scene.Listener.Port));   // it may be that node's still: left alone
    }

    [Fact]
    public async Task A_record_naming_the_wrong_process_id_is_refused()
    {
        // The port's owner is the node, but the record points at some other live process.
        using var scene = new Scene();
        scene.Processes.Running(OtherPid, Started, scene.Exe);
        scene.App.Records.Write(scene.HonestRecord with { Pid = OtherPid });

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task A_record_with_another_start_time_is_refused_and_removed_as_left_over()
    {
        // Same process id, started at another time: the id was handed to a new process.
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord with { StartedUtcTicks = Started.AddMinutes(-7).Ticks });

        await scene.RefusedAsync();

        Assert.Null(scene.App.Records.Read(scene.Listener.Port));
        Assert.Contains(scene.App.OwnershipLog.Lines, l => l.Message.Contains("Removed a left-over node record"));
    }

    [Fact]
    public async Task A_start_time_within_the_reading_slack_is_the_same_process()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord with { StartedUtcTicks = Started.AddMilliseconds(900).Ticks });

        await scene.App.Daemon.EnsureRunningAsync();

        Assert.NotNull(await scene.App.Rpc.GetNetworkInfoAsync());
    }

    [Fact]
    public async Task A_record_naming_a_process_that_is_not_this_wallets_blazecoind_is_refused()
    {
        using var scene = new Scene();
        scene.Processes.Running(NodePid, Started, Path.Combine(Path.GetTempPath(), "something-else", "blazecoind.exe"));
        scene.App.Records.Write(scene.HonestRecord);

        await scene.RefusedAsync();

        Assert.Contains(scene.App.OwnershipLog.Lines, l => l.Level == LogLevel.Warning && l.Message.Contains("is not this wallet's blazecoind"));
    }

    [Fact]
    public async Task A_record_for_another_data_folder_is_refused()
    {
        // The cookie this window would send belongs to its own data folder, not that node's.
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord with { DataDir = Path.Combine(Path.GetTempPath(), "another-datadir") });

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task A_record_whose_process_is_gone_is_ignored_and_removed()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        scene.Processes.Dies(NodePid);
        scene.Ports.OwnedBy(OtherPid);   // something else has the port now

        await scene.RefusedAsync();

        Assert.Null(scene.App.Records.Read(scene.Listener.Port));
    }

    [Fact]
    public async Task A_process_that_cannot_be_examined_is_refused()
    {
        using var scene = new Scene();
        scene.Processes.Running(NodePid, null, null);   // another user's process: no start time, no program path
        scene.App.Records.Write(scene.HonestRecord);

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task Where_the_platform_cannot_say_who_owns_the_port_a_record_is_not_enough()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        scene.Ports.Listeners = null;

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task A_listener_the_port_table_does_not_show_is_not_taken_for_the_recorded_node_still_starting()
    {
        // The record stands up and its process is alive, but the table shows that process owning
        // nothing, while something does accept connections on the port (a listener the platform
        // does not list, such as another user's where only one's own are shown).
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        scene.Ports.Listeners = [];

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task A_window_with_no_blazecoind_of_its_own_has_nothing_to_compare_with_and_refuses()
    {
        using var scene = new Scene(exeKnown: false);
        scene.App.Records.Write(scene.HonestRecord);

        await scene.RefusedAsync();
    }

    [Fact]
    public async Task When_the_first_windows_node_stops_the_second_window_stops_sending()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        await scene.App.Daemon.EnsureRunningAsync();
        await scene.App.Rpc.GetNetworkInfoAsync();

        scene.Processes.Dies(NodePid);   // the listener stays: it stands for whatever takes the port next

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => scene.App.Rpc.UnlockWalletAsync("correct horse battery staple", 60));
        Assert.Equal(DaemonRefusalReason.NodeStopped, refused.Refusal.Reason);
        Assert.Single(scene.Listener.Requests);   // only the one from before
        // What a page shows is the refusal's own text, with nothing around it that is not true
        // of it (review of 2026-12-23: it was wrapped in "appears to be offline ... make sure the
        // daemon is running on the correct port").
        Assert.Equal(refused.Refusal.Message, await scene.App.Rpc.CheckConnectionAsync());
        Assert.Contains("Click Retry", refused.Refusal.Message);
        Assert.DoesNotContain("Close the wallet", refused.Refusal.Message);
    }

    [Fact]
    public async Task When_another_process_takes_the_port_later_the_second_window_stops_sending()
    {
        using var scene = new Scene();
        scene.App.Records.Write(scene.HonestRecord);
        await scene.App.Daemon.EnsureRunningAsync();
        await scene.App.Rpc.GetNetworkInfoAsync();

        scene.Ports.OwnedBy(OtherPid);

        var refused = await Assert.ThrowsAsync<DaemonNotOursException>(() => scene.App.Rpc.GetNetworkInfoAsync());
        Assert.Equal(DaemonRefusalReason.PortTaken, refused.Refusal.Reason);
        Assert.Single(scene.Listener.Requests);
    }

    [Fact]
    public async Task A_first_windows_node_that_is_still_starting_is_waited_for_not_doubled()
    {
        // The record is there and its process is alive, but nothing listens yet. Launching a
        // second node on the same data folder would only fail; the window waits for the first.
        var port = TestPorts.Next();
        var ports = new ScriptedPorts();
        var processes = new ScriptedProcesses();
        processes.Running(NodePid, Started, FakeNode.Exe);
        using var app = new AppWiring($"http://127.0.0.1:{port}", Cookie, exePath: FakeNode.Exe, ports: ports, processes: processes);
        app.Records.Write(new DaemonOwnerRecord(NodePid, Started.Ticks, port, app.DataDir));

        await app.Daemon.EnsureRunningAsync();

        Assert.False(app.Daemon.WeStartedIt);
        Assert.Null(FakeNode.Pid(app.DataDir));
        await Assert.ThrowsAsync<DaemonNotReadyException>(() => app.Rpc.GetNetworkInfoAsync());

        // If what then opens the port is not that process, it is refused like any other.
        ports.OwnedBy(OtherPid);
        await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());
    }

    // ---- with the operating system's own answers ----

    [WindowsFact]
    public async Task For_real_a_record_naming_this_very_process_which_does_own_the_listener_is_accepted()
    {
        // The test process stands in for the first window's node: it IS a live process with a
        // start time and a program path, and it owns the loopback listener. Nothing is scripted.
        using var me = Process.GetCurrentProcess();
        using var listener = new LoopbackListener(Node);
        using var app = new AppWiring(listener.Url, Cookie, exePath: Environment.ProcessPath!);
        app.Records.Write(new DaemonOwnerRecord(me.Id, me.StartTime.ToUniversalTime().Ticks, listener.Port, app.DataDir));

        await app.Daemon.EnsureRunningAsync();

        Assert.NotNull(await app.Rpc.GetNetworkInfoAsync());
        Assert.Equal(AppWiring.Basic(Cookie), Assert.Single(listener.Requests).Authorization);
    }

    [WindowsFact]
    public async Task For_real_the_same_record_is_refused_when_this_process_is_not_the_wallets_blazecoind()
    {
        using var me = Process.GetCurrentProcess();
        using var listener = new LoopbackListener(Node);
        using var app = new AppWiring(listener.Url, Cookie, exePath: FakeNode.Exe);   // the wallet's node program is another file
        app.Records.Write(new DaemonOwnerRecord(me.Id, me.StartTime.ToUniversalTime().Ticks, listener.Port, app.DataDir));

        await app.Daemon.EnsureRunningAsync();

        await Assert.ThrowsAsync<DaemonNotOursException>(() => app.Rpc.GetNetworkInfoAsync());
        Assert.Empty(listener.Requests);
    }
}

/// <summary>The adoption rule and the record file, each alone.</summary>
public class DaemonOwnerRecordTests : IDisposable
{
    private static readonly DateTime Started = new(2026, 12, 23, 9, 30, 0, DateTimeKind.Utc);
    private static readonly string Exe = Path.Combine(Path.GetTempPath(), "wallet", "blazecoind.exe");
    private static readonly string DataDir = Path.Combine(Path.GetTempPath(), "wallet-datadir");
    private static readonly DaemonOwnerRecord Record = new(4242, Started.Ticks, 18443, DataDir);
    private readonly string _dir = Path.Combine(AppWiring.NewFolder("r23-store-"), "made-on-first-write");

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_dir)!, recursive: true); } catch { /* best effort */ }
    }

    private static ProcessFacts Live(DateTime? started, string? image) => new(4242, started, image, () => true);

    [Fact]
    public void The_honest_record_is_ours()
    {
        Assert.Equal(AdoptionVerdict.Ours, DaemonAdoption.Judge(Record, Live(Started, Exe), Exe, DataDir).Verdict);
    }

    [WindowsFact("the paths in it are written the way Windows writes them")]
    public void Paths_are_compared_as_paths_not_as_text()
    {
        var verdict = DaemonAdoption.Judge(Record, Live(Started, Exe.ToUpperInvariant()), Exe.Replace('\\', '/'), DataDir + "\\").Verdict;

        Assert.Equal(AdoptionVerdict.Ours, verdict);
    }

    [Fact]
    public void No_live_process_is_stale()
    {
        Assert.Equal(AdoptionVerdict.Stale, DaemonAdoption.Judge(Record, null, Exe, DataDir).Verdict);
    }

    [Theory]
    [InlineData(-3)]
    [InlineData(3)]
    [InlineData(86400)]
    public void A_start_time_further_off_than_the_slack_is_stale(int seconds)
    {
        Assert.Equal(AdoptionVerdict.Stale, DaemonAdoption.Judge(Record, Live(Started.AddSeconds(seconds), Exe), Exe, DataDir).Verdict);
    }

    [Theory]
    [InlineData(-1.5)]
    [InlineData(0)]
    [InlineData(1.5)]
    public void A_start_time_inside_the_slack_is_the_same_process(double seconds)
    {
        Assert.Equal(AdoptionVerdict.Ours, DaemonAdoption.Judge(Record, Live(Started.AddSeconds(seconds), Exe), Exe, DataDir).Verdict);
    }

    [Fact]
    public void Each_other_way_of_not_matching_is_not_ours()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "elsewhere", "blazecoind.exe");

        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(Started, elsewhere), Exe, DataDir).Verdict);          // another program
        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(Started, Exe), elsewhere, DataDir).Verdict);          // this window's node program is another
        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(Started, Exe), null, DataDir).Verdict);               // this window has none
        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(Started, Exe), Exe, DataDir + "-other").Verdict);     // another data folder
        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(null, Exe), Exe, DataDir).Verdict);                   // start time not readable
        Assert.Equal(AdoptionVerdict.NotOurs, DaemonAdoption.Judge(Record, Live(Started, null), Exe, DataDir).Verdict);               // program not readable
    }

    // ---- the file ----

    [Fact]
    public void A_record_written_is_read_back_and_the_folder_is_made_on_the_way()
    {
        var store = new DaemonOwnerRecordStore(_dir);
        Assert.Null(store.Read(18443));

        store.Write(Record);

        Assert.Equal(Record, new DaemonOwnerRecordStore(_dir).Read(18443));
        Assert.Equal(["node-owner-18443.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));   // and no temp file left behind
    }

    [Fact]
    public void Each_port_has_its_own_record_and_a_newer_one_replaces_the_older()
    {
        var store = new DaemonOwnerRecordStore(_dir);
        store.Write(Record);
        store.Write(Record with { Port = 18444, Pid = 5 });
        store.Write(Record with { Pid = 7 });

        Assert.Equal(7, store.Read(18443)!.Pid);
        Assert.Equal(5, store.Read(18444)!.Pid);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"Pid\":4242,\"StartedUtcTicks\":1,\"Port\":18444,\"DataDir\":\"x\"}")]   // a record about another port, under this port's name
    [InlineData("{\"Pid\":0,\"StartedUtcTicks\":1,\"Port\":18443,\"DataDir\":\"x\"}")]      // no process
    [InlineData("{\"Pid\":4242,\"StartedUtcTicks\":1,\"Port\":18443}")]                     // no data folder
    [InlineData("null")]
    public void A_file_that_is_not_a_usable_record_is_no_record_and_is_removed(string content)
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "node-owner-18443.json");
        File.WriteAllText(file, content);

        Assert.Null(new DaemonOwnerRecordStore(_dir).Read(18443));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void An_oversized_file_is_not_read_as_a_record()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "node-owner-18443.json");
        File.WriteAllText(file, "{\"Pid\":4242,\"StartedUtcTicks\":1,\"Port\":18443,\"DataDir\":\"" + new string('x', 5000) + "\"}");

        Assert.Null(new DaemonOwnerRecordStore(_dir).Read(18443));
    }

    [Fact]
    public void Remove_takes_away_only_the_record_it_is_given()
    {
        var store = new DaemonOwnerRecordStore(_dir);
        store.Write(Record with { Pid = 7 });   // a newer node's, written by another window since

        store.Remove(Record);
        Assert.Equal(7, store.Read(18443)!.Pid);

        store.Remove(Record with { Pid = 7 });
        Assert.Null(store.Read(18443));
    }

    [Fact]
    public void With_no_folder_to_keep_records_in_the_store_keeps_nothing_and_does_not_fail()
    {
        var store = new DaemonOwnerRecordStore(null);

        store.Write(Record);
        store.Remove(Record);

        Assert.Null(store.Read(18443));
    }

    // What a platform answers when asked for its folders, written so the paths are whole on any machine.
    private static readonly string Home = Path.Combine(Path.GetTempPath(), "home-of-u");
    private static Func<Environment.SpecialFolder, string> Folders(string local) => folder => folder switch
    {
        Environment.SpecialFolder.LocalApplicationData => local,
        Environment.SpecialFolder.UserProfile => Home,
        _ => "",
    };

    [Fact]
    public void The_default_folder_is_the_users_own_local_application_data()
    {
        var local = Path.Combine(Home, "AppData", "Local");

        Assert.Equal(Path.Combine(local, "BlazecoinWalletV2"), DaemonOwnerRecordStore.DefaultDirectory(onAMac: false, Folders(local)));
    }

    [Fact]
    public void On_a_Mac_the_folder_is_under_the_users_Library_and_never_in_Documents()
    {
        // Mac Catalyst answers "local application data" with the user's DOCUMENTS folder: the record turned up
        // in Finder, and would be synced where iCloud keeps Documents (first Mac run, 2026-12-23).
        var whatMacCatalystAnswers = Path.Combine(Home, "Documents");

        var dir = DaemonOwnerRecordStore.DefaultDirectory(onAMac: true, Folders(whatMacCatalystAnswers));

        Assert.Equal(Path.Combine(Home, "Library", "Application Support", "BlazecoinWalletV2"), dir);
        Assert.DoesNotContain("Documents", dir);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_platform_that_names_no_folder_or_half_a_path_gets_no_record_store(bool onAMac)
    {
        Assert.Null(DaemonOwnerRecordStore.DefaultDirectory(onAMac, _ => ""));
        Assert.Null(DaemonOwnerRecordStore.DefaultDirectory(onAMac, _ => "not-a-whole-path"));
    }

    [Fact]
    public void On_this_machine_the_default_folder_is_a_whole_path_of_the_users_own()
    {
        var dir = DaemonOwnerRecordStore.DefaultDirectory();

        Assert.NotNull(dir);
        Assert.True(Path.IsPathFullyQualified(dir));
        Assert.EndsWith("BlazecoinWalletV2", dir);
    }
}

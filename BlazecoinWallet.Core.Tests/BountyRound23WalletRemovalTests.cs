using System.Diagnostics;
using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Wallets;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// Found in the triage of bug-bounty round twenty-three (2026-12-23): Remove deleted the wallet's
/// folder under the platform's DEFAULT data folder whatever node the window had been started for.
/// A window started with <c>--datadir</c> for a second node unloaded the wallet there and then
/// deleted the folder of a same-named wallet of the first node. And a removed wallet's saved
/// receive addresses stayed in the list.
/// <para>Every folder these tests touch is under a throwaway directory made here, beside the test
/// binaries. "The platform default" is a folder in it too: the real one is never looked at.</para>
/// </summary>
public sealed class BountyRound23WalletRemovalTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "r23-removal-" + Guid.NewGuid().ToString("N"));
    private string DefaultDir => Path.Combine(_root, "default");      // stands in for the platform default data folder
    private string ProfileDir => Path.Combine(_root, "profile");      // the data folder of a second node (--datadir)

    public BountyRound23WalletRemovalTests()
    {
        Directory.CreateDirectory(DefaultDir);
        Directory.CreateDirectory(ProfileDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string MakeWallet(string walletsDir, string name, bool withWalletFile = true)
    {
        var folder = Path.Combine(walletsDir, name);
        Directory.CreateDirectory(folder);
        if (withWalletFile) File.WriteAllText(Path.Combine(folder, "wallet.dat"), "not a real wallet");
        File.WriteAllText(Path.Combine(folder, "other.file"), "x");
        return folder;
    }

    private sealed class LogPath(string? path, Exception? unanswered = null) : INodeLogPathRpc
    {
        public int Asked { get; private set; }
        public Task<string?> GetLogPathAsync(CancellationToken ct = default)
        {
            Asked++;
            return unanswered is null ? Task.FromResult(path) : Task.FromException<string?>(unanswered);
        }
    }

    private static IConfiguration Config(string? dataDir, string? rpcUrl = null)
    {
        var config = Substitute.For<IConfiguration>();
        config["Blazecoind:DataDir"].Returns(dataDir);
        config["Blazecoind:RpcUrl"].Returns(rpcUrl);
        return config;
    }

    private DaemonWalletDirectory Directory_(string? configured, string? logPath = null, string? rpcUrl = null) =>
        new(Config(configured, rpcUrl), new LogPath(logPath), () => DefaultDir);

    private WalletFolders Folders(string? configured, string? logPath = null) => new(Directory_(configured, logPath));

    private sealed class Context(string? active) : IWalletContext
    {
        public string? Active { get; private set; } = active;
        public event Action? Changed;
        public void SetActive(string? name) { Active = name; Changed?.Invoke(); }
    }

    /// <summary>A node with these wallets on disk and loaded; unloading one takes it off the loaded list.</summary>
    private static IWalletRpc Node(List<string>? journal, params string[] wallets)
    {
        var loaded = wallets.ToList();
        var rpc = Substitute.For<IWalletRpc>();
        rpc.ListWalletsAsync().Returns(_ => Task.FromResult(loaded.ToList()));
        rpc.ListWalletDirAsync().Returns(_ => Task.FromResult(wallets.ToList()));
        rpc.UnloadWalletAsync(Arg.Any<string>()).Returns(call =>
        {
            journal?.Add("unload " + call.Arg<string>());
            loaded.Remove(call.Arg<string>());
            return Task.CompletedTask;
        });
        return rpc;
    }

    private sealed class JournalFolders(List<string> journal, Exception? findFails = null, Exception? deleteFails = null) : IWalletFolders
    {
        public Task<string> FindAsync(string walletName, CancellationToken ct = default)
        {
            journal.Add("find " + walletName);
            return findFails is null ? Task.FromResult("x") : Task.FromException<string>(findFails);
        }

        public Task DeleteAsync(string walletName, CancellationToken ct = default)
        {
            journal.Add("delete " + walletName);
            return deleteFails is null ? Task.CompletedTask : Task.FromException(deleteFails);
        }
    }

    private sealed class JournalCleanup(List<string> journal, Exception? fails = null) : IRemovedWalletCleanup
    {
        public Task ForgetWalletAsync(string wallet)
        {
            journal.Add("forget " + wallet);
            return fails is null ? Task.CompletedTask : Task.FromException(fails);
        }
    }

    // ---- where the node keeps its wallets ----

    [Fact]
    public async Task The_wallet_directory_is_under_the_data_folder_the_window_was_started_for()
    {
        Assert.Equal(ProfileDir, await Directory_(configured: ProfileDir).ResolveAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task With_no_data_folder_given_it_is_the_platform_default(string? configured)
    {
        Assert.Equal(DefaultDir, await Directory_(configured).ResolveAsync());
    }

    [Fact]
    public async Task Wallets_are_in_the_wallets_folder_when_there_is_one_as_the_node_itself_decides()
    {
        Assert.Equal(ProfileDir, await Directory_(ProfileDir).ResolveAsync());
        Directory.CreateDirectory(Path.Combine(ProfileDir, "wallets"));
        Assert.Equal(Path.Combine(ProfileDir, "wallets"), await Directory_(ProfileDir).ResolveAsync());
    }

    [Fact]
    public async Task When_the_node_says_it_runs_in_another_folder_no_wallet_directory_is_given_out()
    {
        // The window was told one folder (or none, so the default) and talks to a node living in another.
        var directory = Directory_(configured: null, logPath: Path.Combine(ProfileDir, "debug.log"));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => directory.ResolveAsync());

        Assert.Contains(ProfileDir, refused.Message);
        Assert.Contains(DefaultDir, refused.Message);
        Assert.Contains("nothing was done", refused.Message);
    }

    [Fact]
    public async Task The_nodes_own_word_agreeing_lets_the_configured_folder_stand_and_so_does_an_answer_that_names_no_log()
    {
        var sameFolderWrittenAnotherWay = Path.Combine(ProfileDir, ".", "debug.log").Replace('\\', '/');
        if (!OperatingSystem.IsLinux()) sameFolderWrittenAnotherWay = sameFolderWrittenAnotherWay.ToUpperInvariant();

        Assert.Equal(ProfileDir, await Directory_(ProfileDir + Path.DirectorySeparatorChar, sameFolderWrittenAnotherWay).ResolveAsync());
        // The node ANSWERED, and its answer names no log file: there is nothing to disagree with.
        Assert.Equal(ProfileDir, await Directory_(ProfileDir, logPath: null).ResolveAsync());
        Assert.Equal(ProfileDir, await Directory_(ProfileDir, logPath: "").ResolveAsync());
    }

    public static TheoryData<Exception> Unanswered => new()
    {
        new DaemonBusyException("Work queue depth exceeded"),                 // HTTP 503: every worker busy
        new HttpRequestException("connection refused"),
        new TimeoutException("RPC call to getrpcinfo timed out after 30 seconds"),
        new RpcException(-28, "Loading block index..."),
        new RpcException(-32601, "Method not found"),
    };

    [Theory, MemberData(nameof(Unanswered))]
    public async Task A_question_the_node_did_not_answer_is_a_refusal_not_agreement(Exception unanswered)
    {
        // Review of 2026-12-23: a node that was busy, starting or unreachable read as "it did not
        // say", the check was skipped, and the folder under the window's own data folder was
        // deleted on the window's word alone - with --externaldaemon=1 and --rpcurl aimed at
        // another node, that is a same-named wallet of the wrong node.
        var node = new LogPath(null, unanswered);
        var directory = new DaemonWalletDirectory(Config(ProfileDir), node, () => DefaultDir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => directory.ResolveAsync());

        Assert.Contains("did not answer", refused.Message);
        Assert.Contains("nothing was done", refused.Message);
        Assert.Contains(unanswered.Message, refused.Message);
        Assert.Equal(1, node.Asked);
    }

    [Theory, MemberData(nameof(Unanswered))]
    public async Task Remove_stops_before_unloading_when_the_node_does_not_answer_where_it_lives(Exception unanswered)
    {
        var folder = MakeWallet(ProfileDir, "Savings");
        var journal = new List<string>();
        var folders = new WalletFolders(new DaemonWalletDirectory(Config(ProfileDir), new LogPath(null, unanswered), () => DefaultDir));
        var manager = new WalletManager(Node(journal, "Primary", "Savings"), new Context("Primary"), folders: folders);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync("Savings"));

        Assert.Contains("nothing was done", refused.Message);
        Assert.Empty(journal);                                              // not unloaded
        Assert.True(File.Exists(Path.Combine(folder, "wallet.dat")));       // not deleted
    }

    // ---- a wallet directory set somewhere else ----

    private void WriteConf(string dataDir, string text, string name = "blazecoin.conf") =>
        File.WriteAllText(Path.Combine(dataDir, name), text);

    [Theory]
    [InlineData("walletdir=D:\\Elsewhere\\wallets")]
    [InlineData("  walletdir = /mnt/elsewhere  ")]
    [InlineData("server=1\ntxindex=1\nwalletdir=/mnt/elsewhere\nwallet=Primary")]
    [InlineData("main.walletdir=/mnt/elsewhere")]
    [InlineData("[main]\nwalletdir=/mnt/elsewhere")]
    [InlineData("WalletDir=/mnt/elsewhere")]
    [InlineData("walletdir=/mnt/elsewhere # where the big disk is")]
    [InlineData("walletdir=")]
    public async Task A_node_conf_that_sets_a_wallet_directory_is_a_reason_to_refuse(string conf)
    {
        // Review of 2026-12-23: the node then lists and loads its wallets from THAT folder, while
        // Remove would have deleted a left-over folder of the same name under the data folder.
        var stale = MakeWallet(ProfileDir, "Savings");
        WriteConf(ProfileDir, conf);
        var folders = Folders(ProfileDir, logPath: Path.Combine(ProfileDir, "debug.log"));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => folders.DeleteAsync("Savings"));

        Assert.Contains("walletdir", refused.Message);
        Assert.Contains("nothing was done", refused.Message);
        Assert.True(File.Exists(Path.Combine(stale, "wallet.dat")));
    }

    [Fact]
    public async Task A_conf_file_it_includes_is_read_too()
    {
        WriteConf(ProfileDir, "server=1\nincludeconf=more.conf   # the settings for the big disk\n");
        WriteConf(ProfileDir, "walletdir=/mnt/elsewhere\n", "more.conf");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Directory_(ProfileDir).ResolveAsync());

        Assert.Contains("walletdir", refused.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("server=1\ntxindex=1\nwallet=Primary\n")]
    [InlineData("# walletdir=/mnt/elsewhere")]
    [InlineData("#walletdir=/mnt/elsewhere\nwallet=Primary")]
    [InlineData("wallet=walletdir")]
    [InlineData("mywalletdir=/x\nwalletdirs=/y")]
    [InlineData("listen   # unlike main.walletdir")]
    public async Task A_conf_that_sets_no_wallet_directory_changes_nothing(string conf)
    {
        WriteConf(ProfileDir, conf);

        Assert.Equal(ProfileDir, await Directory_(ProfileDir).ResolveAsync());
    }

    // Second review of 2026-12-23: a conf (or a file it includes) that is enormous, on another
    // computer, or a device would have held Remove up on the window's own thread. None is read.

    [Theory]
    [InlineData("blazecoin.conf")]
    [InlineData("more.conf")]
    public async Task A_conf_too_large_to_be_a_conf_is_not_read_through_and_is_a_reason_to_refuse(string which)
    {
        WriteConf(ProfileDir, "server=1\nincludeconf=more.conf\n");
        WriteConf(ProfileDir, "server=1\n", "more.conf");
        File.WriteAllText(Path.Combine(ProfileDir, which), "includeconf=more.conf\n" + string.Concat(Enumerable.Repeat("# padding padding padding padding\n", 40_000)) + "walletdir=/mnt/elsewhere\n");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Directory_(ProfileDir).ResolveAsync());

        Assert.Contains(which, refused.Message);
        Assert.Contains("too large", refused.Message);
        Assert.Contains("nothing was done", refused.Message);
    }

    public static TheoryData<string> OddIncludes => OperatingSystem.IsWindows()
        ? new() { @"\\127.0.0.1\no-such-share\more.conf", "//127.0.0.1/no-such-share/more.conf", @"\\.\NUL", "NUL", "CON", "con.conf", "COM3", @"\\?\C:\more.conf" }
        : new() { "//127.0.0.1/no-such-share/more.conf", @"\\127.0.0.1\no-such-share\more.conf" };

    [Theory, MemberData(nameof(OddIncludes))]
    public async Task An_included_file_that_is_not_a_plain_file_of_this_computer_is_not_opened_and_is_a_reason_to_refuse(string include)
    {
        // (The share is asked of this computer itself, so even the code this replaces sent nothing out.)
        WriteConf(ProfileDir, "server=1\nincludeconf=" + include + "\n");

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Directory_(ProfileDir).ResolveAsync());

        Assert.Contains("includeconf", refused.Message);
        Assert.Contains("nothing was done", refused.Message);
    }

    [Fact]
    public async Task A_conf_that_cannot_be_read_is_a_reason_to_refuse_not_to_assume()
    {
        WriteConf(ProfileDir, "server=1\n");
        using var held = new FileStream(Path.Combine(ProfileDir, "blazecoin.conf"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Directory_(ProfileDir).ResolveAsync());

        Assert.Contains("blazecoin.conf", refused.Message);
        Assert.Contains("nothing was done", refused.Message);
    }

    [Theory]
    [InlineData("debug.log")]                           // no folder at all
    [InlineData("data/debug.log")]
    public async Task A_log_path_that_is_not_a_full_path_of_this_computer_is_a_reason_to_refuse_not_to_guess(string logPath)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Directory_(ProfileDir, logPath).ResolveAsync());

        Assert.Contains(logPath, refused.Message);
        Assert.Contains("nothing was done", refused.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://127.0.0.1:55413")]
    [InlineData("http://localhost:55413/")]
    [InlineData("http://[::1]:7001")]
    public async Task A_node_on_this_computer_has_its_wallet_folders_here(string? rpcUrl)
    {
        Assert.Equal(ProfileDir, await Directory_(ProfileDir, rpcUrl: rpcUrl).ResolveAsync());
    }

    [Theory]
    [InlineData("http://192.168.1.20:55413")]
    [InlineData("http://node.example:55413")]
    [InlineData("not a url")]
    public async Task A_node_on_another_computer_has_no_wallet_folders_here_whatever_is_on_this_disk_under_the_same_name(string rpcUrl)
    {
        var local = MakeWallet(ProfileDir, "Savings");
        var node = new LogPath(Path.Combine(ProfileDir, "debug.log"));       // even if it claims the very same folder
        var folders = new WalletFolders(new DaemonWalletDirectory(Config(ProfileDir, rpcUrl), node, () => DefaultDir));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => folders.DeleteAsync("Savings"));

        Assert.Contains("not on this computer", refused.Message);
        Assert.Equal(0, node.Asked);
        Assert.True(File.Exists(Path.Combine(local, "wallet.dat")));
    }

    // ---- the folder that may be deleted ----

    [Fact]
    public async Task A_wallet_folder_is_found_under_the_wallet_directory_and_only_that_folder_is_deleted()
    {
        var savings = MakeWallet(ProfileDir, "Savings");
        var spare = MakeWallet(ProfileDir, "Spare Laptop Wallet");
        var folders = Folders(ProfileDir);

        Assert.Equal(savings, await folders.FindAsync("Savings"));
        Assert.True(Directory.Exists(savings));                     // finding changes nothing

        await folders.DeleteAsync("Savings");

        Assert.False(Directory.Exists(savings));
        Assert.True(File.Exists(Path.Combine(spare, "wallet.dat")));
        await folders.DeleteAsync("Spare Laptop Wallet");           // a name with spaces is a plain name
        Assert.False(Directory.Exists(spare));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../default/Savings")]
    [InlineData("..\\default\\Savings")]
    [InlineData("Savings/..")]
    [InlineData("sub/Savings")]
    [InlineData("sub\\Savings")]
    [InlineData("Sav..ings")]
    [InlineData("Savings.")]
    [InlineData("Savings ")]
    [InlineData(" Savings")]
    [InlineData("/Savings")]
    [InlineData("C:\\Savings")]
    public async Task A_name_that_is_not_one_plain_folder_name_is_refused_and_nothing_is_deleted(string name)
    {
        var inProfile = MakeWallet(ProfileDir, "Savings");
        var inDefault = MakeWallet(DefaultDir, "Savings");
        MakeWallet(Path.Combine(ProfileDir, "sub"), "Savings");
        var folders = Folders(ProfileDir);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => folders.DeleteAsync(name));
        await Assert.ThrowsAsync<InvalidOperationException>(() => folders.FindAsync(name));

        Assert.Equal("Unsafe wallet name.", refused.Message);
        Assert.True(File.Exists(Path.Combine(inProfile, "wallet.dat")));
        Assert.True(File.Exists(Path.Combine(inDefault, "wallet.dat")));
        Assert.True(File.Exists(Path.Combine(ProfileDir, "sub", "Savings", "wallet.dat")));
    }

    [Fact]
    public void A_folder_outside_the_wallet_directory_or_under_another_name_is_refused_whatever_the_name_looks_like()
    {
        // The second check, on its own: the name is plain, and the folder is still not that
        // wallet's folder in THIS node's wallet directory.
        var inProfile = MakeWallet(ProfileDir, "Savings");
        var inDefault = MakeWallet(DefaultDir, "Savings");
        var nested = MakeWallet(Path.Combine(ProfileDir, "sub"), "Savings");
        var other = MakeWallet(ProfileDir, "Other");

        WalletFolders.RequireWalletFolderOf(ProfileDir, "Savings", inProfile);                       // the one that is right

        foreach (var wrong in new[] { inDefault, nested, other, ProfileDir, _root, Path.Combine(inProfile, "..", "..", "default", "Savings") })
        {
            var refused = Assert.Throws<InvalidOperationException>(() => WalletFolders.RequireWalletFolderOf(ProfileDir, "Savings", wrong));
            Assert.Contains("not deleting", refused.Message);
        }
    }

    [Fact]
    public async Task A_folder_that_is_missing_or_holds_no_wallet_file_is_not_deleted()
    {
        var notAWallet = MakeWallet(ProfileDir, "Documents", withWalletFile: false);
        var folders = Folders(ProfileDir);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => folders.DeleteAsync("NoSuchWallet"));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => folders.DeleteAsync("Documents"));

        Assert.Contains("no wallet.dat", refused.Message);
        Assert.True(File.Exists(Path.Combine(notAWallet, "other.file")));
    }

    [Fact]
    public async Task A_wallet_directory_that_does_not_exist_is_an_error_not_a_reason_to_look_elsewhere()
    {
        MakeWallet(DefaultDir, "Savings");
        var folders = Folders(Path.Combine(_root, "never-made"));

        var refused = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => folders.DeleteAsync("Savings"));

        Assert.StartsWith("Wallet directory not found", refused.Message);      // said as what it is, not as a missing wallet
        Assert.True(Directory.Exists(Path.Combine(DefaultDir, "Savings")));
    }

    [Fact]
    public async Task A_name_that_differs_from_the_folders_name_only_in_case_is_not_that_wallet()
    {
        // On Windows and macOS "savings" opens the folder "Savings"; the node's wallet is called "Savings".
        var savings = MakeWallet(ProfileDir, "Savings");

        await Assert.ThrowsAnyAsync<Exception>(() => Folders(ProfileDir).DeleteAsync("savings"));

        Assert.True(File.Exists(Path.Combine(savings, "wallet.dat")));
    }

    [Fact]
    public async Task A_link_to_a_folder_somewhere_else_is_not_a_wallet_folder()
    {
        var elsewhere = MakeWallet(DefaultDir, "Savings");
        var link = Path.Combine(ProfileDir, "Savings");
        if (!TryLink(link, elsewhere)) return;                      // this machine cannot make links: nothing to show

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Folders(ProfileDir).DeleteAsync("Savings"));

        Assert.Contains("link", refused.Message);
        Assert.True(File.Exists(Path.Combine(elsewhere, "wallet.dat")));
        Assert.True(Directory.Exists(link));
        Directory.Delete(link);                                      // the link itself, not what it points at
        Assert.True(File.Exists(Path.Combine(elsewhere, "wallet.dat")));
    }

    private static bool TryLink(string link, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // A junction: needs no privilege, unlike a symbolic link.
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.WaitForExit(10_000);
            }
            else
            {
                Directory.CreateSymbolicLink(link, target);
            }
            return Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception) { return false; }
    }

    // ---- WalletManager.RemoveAsync ----

    [Fact]
    public async Task A_window_started_for_a_second_node_deletes_that_nodes_wallet_and_not_the_same_named_one_under_the_default_folder()
    {
        var ofThisNode = MakeWallet(ProfileDir, "Savings");
        var ofTheOtherNode = MakeWallet(DefaultDir, "Savings");
        var manager = new WalletManager(Node(null, "Primary", "Savings"), new Context("Primary"), new WalletSwitchNotice(), Folders(configured: ProfileDir));

        Assert.Equal(WalletOpResult.Completed, await manager.RemoveAsync("Savings"));

        Assert.False(Directory.Exists(ofThisNode));
        Assert.True(File.Exists(Path.Combine(ofTheOtherNode, "wallet.dat")));       // was: THIS one was deleted, and the node's own left behind
    }

    [Fact]
    public async Task A_window_with_no_data_folder_given_deletes_under_the_default_folder()
    {
        var ofThisNode = MakeWallet(DefaultDir, "Savings");
        var ofAnotherNode = MakeWallet(ProfileDir, "Savings");
        var manager = new WalletManager(Node(null, "Primary", "Savings"), new Context("Primary"), null, Folders(configured: null));

        await manager.RemoveAsync("Savings");

        Assert.False(Directory.Exists(ofThisNode));
        Assert.True(Directory.Exists(ofAnotherNode));
    }

    [Fact]
    public async Task When_the_window_and_the_node_disagree_about_the_data_folder_nothing_is_unloaded_or_deleted()
    {
        // Started with --rpcurl for a second node but no --datadir: the window believes in the default folder.
        var ofTheOtherNode = MakeWallet(DefaultDir, "Savings");
        var ofThisNode = MakeWallet(ProfileDir, "Savings");
        var rpc = Node(null, "Primary", "Savings");
        var context = new Context("Savings");
        var manager = new WalletManager(rpc, context, new WalletSwitchNotice(),
            Folders(configured: null, logPath: Path.Combine(ProfileDir, "debug.log")));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync("Savings"));

        Assert.Contains("nothing was done", refused.Message);
        await rpc.DidNotReceive().UnloadWalletAsync(Arg.Any<string>());
        Assert.True(Directory.Exists(ofTheOtherNode));
        Assert.True(Directory.Exists(ofThisNode));
        Assert.Equal("Savings", context.Active);
    }

    [Fact]
    public async Task A_manager_that_was_not_told_where_the_wallets_are_removes_nothing()
    {
        // There is no default place to delete from any more.
        var rpc = Node(null, "Primary", "Savings");
        var manager = new WalletManager(rpc, new Context("Primary"), new WalletSwitchNotice());

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync("Savings"));

        Assert.Contains("nothing was removed", refused.Message);
        await rpc.DidNotReceive().UnloadWalletAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task The_folder_is_checked_before_the_wallet_is_unloaded_so_a_removal_that_cannot_finish_is_not_started()
    {
        var journal = new List<string>();
        var context = new Context("Savings");
        var notice = new WalletSwitchNotice();
        var manager = new WalletManager(Node(journal, "Primary", "Savings"), context, notice,
            new JournalFolders(journal, findFails: new DirectoryNotFoundException("Wallet folder not found")), new JournalCleanup(journal));

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => manager.RemoveAsync("Savings"));

        Assert.Equal(new[] { "find Savings" }, journal);            // was: unloaded first, then failed to find the folder
        Assert.Equal("Savings", context.Active);
        Assert.Null(notice.Current);
    }

    [Fact]
    public async Task A_wallet_the_node_does_not_list_in_its_wallet_directory_is_not_removed()
    {
        // A folder of that name exists where the window looks, but it is not a wallet of this node.
        var journal = new List<string>();
        var rpc = Node(journal, "Primary", "Savings");
        rpc.ListWalletDirAsync().Returns(Task.FromResult(new List<string> { "Primary" }));
        var manager = new WalletManager(rpc, new Context("Primary"), null, new JournalFolders(journal), new JournalCleanup(journal));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync("Savings"));

        Assert.Contains("does not list \"Savings\"", refused.Message);
        Assert.Equal(new[] { "find Savings" }, journal);
    }

    [Fact]
    public async Task What_is_kept_for_the_wallet_is_dropped_after_its_folder_is_gone_and_before_the_window_moves_on()
    {
        var journal = new List<string>();
        var context = new Context("Savings");
        context.Changed += () => journal.Add("active " + context.Active);
        var notice = new WalletSwitchNotice();
        var manager = new WalletManager(Node(journal, "Savings", "Primary"), context, notice, new JournalFolders(journal), new JournalCleanup(journal));

        Assert.Equal(WalletOpResult.ActiveReassigned, await manager.RemoveAsync("Savings"));

        Assert.Equal(new[] { "find Savings", "unload Savings", "delete Savings", "forget Savings", "active Primary" }, journal);
        Assert.Equal(("Savings", "Primary"), (notice.Current!.From, notice.Current.To));
    }

    [Fact]
    public async Task When_the_folder_could_not_be_deleted_nothing_kept_for_the_wallet_is_dropped()
    {
        var journal = new List<string>();
        var manager = new WalletManager(Node(journal, "Primary", "Savings"), new Context("Primary"), null,
            new JournalFolders(journal, deleteFails: new IOException("files in use")), new JournalCleanup(journal));

        await Assert.ThrowsAsync<IOException>(() => manager.RemoveAsync("Savings"));

        Assert.Equal(new[] { "find Savings", "unload Savings", "delete Savings" }, journal);
    }

    [Fact]
    public async Task A_failure_dropping_what_was_kept_does_not_leave_the_window_on_the_removed_wallet()
    {
        var journal = new List<string>();
        var context = new Context("Savings");
        var manager = new WalletManager(Node(journal, "Savings", "Primary"), context, new WalletSwitchNotice(),
            new JournalFolders(journal), new JournalCleanup(journal, fails: new InvalidOperationException("storage")));

        Assert.Equal(WalletOpResult.ActiveReassigned, await manager.RemoveAsync("Savings"));

        Assert.Equal("Primary", context.Active);
    }

    [Theory]
    [InlineData("Primary")]
    [InlineData("primary")]
    [InlineData("")]
    public async Task The_protected_wallet_and_an_empty_name_are_refused_before_anything_is_looked_at(string name)
    {
        var journal = new List<string>();
        var manager = new WalletManager(Node(journal, "Primary", "Savings"), new Context("Savings"), null, new JournalFolders(journal), new JournalCleanup(journal));

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RemoveAsync(name));

        Assert.Empty(journal);
    }

    [Fact]
    public async Task Removing_a_wallet_takes_its_saved_receive_addresses_with_it()
    {
        MakeWallet(ProfileDir, "Savings");
        var store = new CountingStore().WithList(("rent", "B-primary", "Primary"), ("holiday", "B-savings", "Savings"), ("old", "B-nobody", null));
        var manager = new WalletManager(Node(null, "Primary", "Savings"), new Context("Primary"), new WalletSwitchNotice(),
            Folders(ProfileDir), new RemovedWalletReceiveAddresses(new ReceiveAddressStore(store)));

        await manager.RemoveAsync("Savings");

        Assert.Equal(new[] { ("rent", "B-primary", (string?)"Primary"), ("old", "B-nobody", null) }, store.Saved());
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Blazecoin.AtomicSwap.Rpc;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace Blazecoin.AtomicSwap.Tests;

/// <summary>The daemons the real-node tests can run, each named by an environment variable.</summary>
public static class RegtestDaemons
{
    /// <summary>A blazecoind built with the timelock rules (the fork3a-timelocks branch).</summary>
    public const string Blazecoin = "BLZ_SWAP_REGTEST_DAEMON";
    /// <summary>A litecoind (Litecoin Core 0.21 or later).</summary>
    public const string Litecoin = "LTC_SWAP_REGTEST_DAEMON";
    /// <summary>A bitcoind (Bitcoin Core).</summary>
    public const string Bitcoin = "BTC_SWAP_REGTEST_DAEMON";
    /// <summary>A dogecoind (Dogecoin Core 1.14, a Bitcoin Core 0.14 code base).</summary>
    public const string Dogecoin = "DOGE_SWAP_REGTEST_DAEMON";

    public static bool Has(string variable) => File.Exists(Environment.GetEnvironmentVariable(variable));
}

/// <summary>Runs only when the Blazecoin daemon is named.</summary>
public sealed class BlazecoinRegtestFactAttribute : FactAttribute
{
    public BlazecoinRegtestFactAttribute()
    {
        if (!RegtestDaemons.Has(RegtestDaemons.Blazecoin))
            Skip = $"Set {RegtestDaemons.Blazecoin} to a blazecoind.exe to run the swaps against real regtest nodes.";
    }
}

/// <summary>Runs only when both the Blazecoin and the Litecoin daemon are named.</summary>
public sealed class BlazecoinLitecoinRegtestTheoryAttribute : TheoryAttribute
{
    public BlazecoinLitecoinRegtestTheoryAttribute()
    {
        if (!RegtestDaemons.Has(RegtestDaemons.Blazecoin) || !RegtestDaemons.Has(RegtestDaemons.Litecoin))
            Skip = $"Set {RegtestDaemons.Blazecoin} and {RegtestDaemons.Litecoin} to run Blazecoin against Litecoin on regtest.";
    }
}

/// <summary>Runs only when the Blazecoin daemon and one other coin's daemon are named.</summary>
public sealed class BlazecoinAndRegtestTheoryAttribute : TheoryAttribute
{
    public BlazecoinAndRegtestTheoryAttribute(string otherDaemonVariable)
    {
        if (!RegtestDaemons.Has(RegtestDaemons.Blazecoin) || !RegtestDaemons.Has(otherDaemonVariable))
            Skip = $"Set {RegtestDaemons.Blazecoin} and {otherDaemonVariable} to run Blazecoin against that coin on regtest.";
    }
}

/// <summary>
/// One regtest node in its own temporary data folder, on its own ports, connected to nobody: a
/// chain of its own. It never reads or writes any other data folder.
/// </summary>
public sealed class RegtestNode : IAsyncDisposable
{
    private readonly Process _process;
    /// <summary>
    /// Five minutes, for the test's own calls to the node. Mining is the slow one: on a new regtest chain
    /// Dogecoin2's node takes about 100 seconds over its first hundred blocks (under a second for every hundred
    /// after, measured 2026-12-14), which at two minutes sometimes ran out and failed a swap test for no fault
    /// of the tool's.
    /// </summary>
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(300) };
    private readonly string _dataDir;
    /// <summary>"swap", or the only wallet of a node from before named wallets.</summary>
    private string _wallet;
    /// <summary>Satoshis per virtual byte for a funding transaction.</summary>
    private decimal _fundingFeeRate;
    private string _mineTo = "";

    private RegtestNode(Process process, string dataDir, int rpcPort, bool namedWallets, decimal fundingFeeRate)
    {
        _process = process;
        _dataDir = dataDir;
        _wallet = namedWallets ? "swap" : JsonRpcConnection.OnlyWallet;
        _fundingFeeRate = fundingFeeRate;
        Url = $"http://127.0.0.1:{rpcPort}";
        CookieFile = Path.Combine(dataDir, "regtest", ".cookie");
    }

    public string Url { get; }
    public string CookieFile { get; private set; }
    /// <summary>The fee a claim or refund should pay on this chain: ten times its relay fee for 1,000 bytes, and never less than 10,000 satoshis. Set by <see cref="StartAnyAsync"/>.</summary>
    public long SuggestedSpendFeeSatoshis { get; private set; } = 10_000;
    private JsonRpcConnection Rpc => new(_http, new RpcSettings(Url, CookieFile));
    public RpcChainClient Client => new(Rpc);
    /// <summary>The node with its wallet.</summary>
    public ChainAccess Access(ChainProfile profile) => new(profile, Client, new RpcFundingWallet(Rpc, _wallet, fundingFeeRate: _fundingFeeRate));
    /// <summary>The same node with NO wallet behind it: it can be read and broadcast to, and that is all.</summary>
    public ChainAccess AccessWithoutWallet(ChainProfile profile) => new(profile, Client, new RpcFundingWallet(Rpc, "no-such-wallet"));

    /// <summary>Starts a node on the daemon named by <paramref name="daemonVariable"/>, with a wallet, and runs <paramref name="prepare"/> on it.</summary>
    private static async Task<RegtestNode> StartAsync(string daemonVariable, Func<RegtestNode, Task> prepare,
        string extraArguments = "", bool namedWallets = true, decimal fundingFeeRate = 10)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "blzswap-regtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var (port, rpcPort) = (FreePort(), FreePort());
        var process = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable(daemonVariable)!)
        {
            Arguments = $"-regtest -datadir=\"{dataDir}\" -port={port} -rpcport={rpcPort} -connect=0 -listen=0 -dnsseed=0 -server=1 -fallbackfee=0.0001 -printtoconsole=0 {extraArguments}",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var node = new RegtestNode(process, dataDir, rpcPort, namedWallets, fundingFeeRate);
        try
        {
            for (var i = 0; ; i++)
            {
                try { await node.RpcAsync("getblockcount"); break; }
                catch (Exception) when (i < 120 && !process.HasExited) { await Task.Delay(500); }
            }
            if (namedWallets) await node.RpcAsync("createwallet", "swap");
            node._mineTo = (string)(await node.RpcAsync("getnewaddress"))!;
            await prepare(node);
            return node;
        }
        catch
        {
            await node.DisposeAsync();   // never leave a daemon running behind a failed start
            throw;
        }
    }

    /// <summary>
    /// Starts ANY Bitcoin-family daemon on regtest with nothing known about it beforehand, and
    /// works out the rest by asking: whether it has named wallets, how it mines, what it charges
    /// to relay, whether it is a Litecoin-style chain that needs an MWEB peg-in, and how many
    /// blocks it takes until the timelock rule is a block rule. Throws, saying what was missing,
    /// when the node cannot be made ready.
    /// </summary>
    public static async Task<RegtestNode> StartAnyAsync(string daemonPath)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "blzswap-regtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var (port, rpcPort) = (FreePort(), FreePort());
        var process = Process.Start(new ProcessStartInfo(daemonPath)
        {
            Arguments = $"-regtest -datadir=\"{dataDir}\" -port={port} -rpcport={rpcPort} -connect=0 -listen=0 -dnsseed=0 -server=1 -fallbackfee=0.0001 -printtoconsole=0 -txindex=1",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var node = new RegtestNode(process, dataDir, rpcPort, namedWallets: false, fundingFeeRate: 10);
        try
        {
            // The cookie: usually regtest/.cookie, but a fork may name its regtest folder differently.
            for (var i = 0; ; i++)
            {
                if (process.HasExited) throw new InvalidOperationException($"The daemon exited at start-up (code {process.ExitCode}): it may not have a regtest mode.");
                var cookie = Directory.Exists(dataDir) ? Directory.EnumerateFiles(dataDir, ".cookie", SearchOption.AllDirectories).FirstOrDefault() : null;
                if (cookie is not null) node.CookieFile = cookie;
                try { if (cookie is not null) { await node.RpcAsync("getblockcount"); break; } }
                catch (Exception) when (i < 240) { }
                if (i >= 240) throw new InvalidOperationException("The node did not answer RPC with a cookie file within two minutes.");
                await Task.Delay(500);
            }

            // Named wallets, or the one unnamed wallet of an older node.
            try
            {
                await node.RpcAsync("createwallet", "swap");
                node._wallet = "swap";
            }
            catch (InvalidOperationException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)) { }

            node._mineTo = (string)(await node.RpcAsync("getnewaddress"))!;

            // Fees from what the node itself asks to relay (coins per 1,000 bytes).
            var relayFee = decimal.Parse((await node.RpcAsync("getnetworkinfo"))!["relayfee"]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
            var relaySatPerKb = (long)(relayFee * Coins.SatoshisPerCoin);
            node._fundingFeeRate = Math.Max(10, relaySatPerKb / 100m);                 // ten times the relay fee, in satoshis per byte
            node.SuggestedSpendFeeSatoshis = Math.Max(10_000, relaySatPerKb * 10);

            // Mine until there are mature coins and the timelock rule is a block rule.
            var triedPegIn = false;
            var miningError = "no error given";
            for (var mined = 0; ; )
            {
                var before = (await node.Client.GetTipAsync()).Height;
                try { await node.MineAnyAsync(100); }
                catch (InvalidOperationException e) when (!triedPegIn) { miningError = e.Message; }
                var height = (await node.Client.GetTipAsync()).Height;
                mined += (int)(height - before);
                if (height >= 300 && await node.Client.EnforcesTimelocksAsync()) break;
                if (height - before < 100)
                {
                    // Stalled. A Litecoin-style chain stops at its MWEB height until coins are pegged in.
                    if (triedPegIn) throw new InvalidOperationException($"Mining stopped at block {height} and an MWEB peg-in did not restart it.");
                    triedPegIn = true;
                    try
                    {
                        var mweb = (string)(await node.RpcAsync("getnewaddress", "", "mweb"))!;
                        await node.RpcAsync("sendtoaddress", mweb, 1);
                    }
                    catch (InvalidOperationException e)
                    {
                        throw new InvalidOperationException($"Mining stopped at block {height} ({miningError}), and this is not a chain an MWEB peg-in restarts ({e.Message}).");
                    }
                }
                if (mined >= 6000) throw new InvalidOperationException($"After {mined} blocks the node still does not report the timelock rule (CHECKLOCKTIMEVERIFY) as a block rule.");
            }
            return node;
        }
        catch
        {
            await node.DisposeAsync();
            throw;
        }
    }

    /// <summary>Mines with <c>generatetoaddress</c>, or <c>generate</c> on a node that has no such call.</summary>
    private async Task MineAnyAsync(int blocks)
    {
        try { await RpcAsync("generatetoaddress", blocks, _mineTo); }
        catch (InvalidOperationException e) when (e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)) { await RpcAsync("generate", blocks); }
    }

    /// <summary>Past coinbase maturity, with coins to spend. The timelock rules are block rules from block 1 on this chain's regtest.</summary>
    public static Task<RegtestNode> StartBlazecoinAsync() => StartAsync(RegtestDaemons.Blazecoin, node => node.MineAsync(130));

    /// <summary>
    /// Litecoin regtest needs two things first. MWEB activates at block 432 and the chain stops
    /// there until a transaction pegs coins in (Litecoin's own test framework does the same).
    /// And CHECKLOCKTIMEVERIFY becomes a block rule only at block 1,351, so the chain is mined
    /// past it: a refund must be refused by consensus, not only by the mempool's policy.
    /// </summary>
    public static Task<RegtestNode> StartLitecoinAsync() => StartAsync(RegtestDaemons.Litecoin, async node =>
    {
        await node.MineAsync(431);
        var mweb = (string)(await node.RpcAsync("getnewaddress", "", "mweb"))!;
        await node.RpcAsync("sendtoaddress", mweb, 1);
        await node.MineAsync(969);
    });

    /// <summary>Past coinbase maturity, with coins to spend. The timelock rules are block rules from block 1 on Bitcoin's regtest.</summary>
    public static Task<RegtestNode> StartBitcoinAsync() => StartAsync(RegtestDaemons.Bitcoin, node => node.MineAsync(130));

    /// <summary>
    /// Dogecoin Core 1.14 is a Bitcoin Core 0.14 code base: one unnamed wallet, and blocks read
    /// through the transaction index. CHECKLOCKTIMEVERIFY becomes a block rule at block 1,351 of
    /// its regtest, so the chain is mined past it. Its relay fee per byte is 100 times Bitcoin's:
    /// the funding transaction pays 0.01 DOGE per 1,000 bytes.
    /// </summary>
    public static Task<RegtestNode> StartDogecoinAsync() => StartAsync(RegtestDaemons.Dogecoin, async node =>
    {
        for (var mined = 0; mined < 1400; mined += 100) await node.MineAsync(100);
    }, extraArguments: "-txindex=1", namedWallets: false, fundingFeeRate: 1000);

    public Task MineAsync(int blocks = 1) => RpcAsync("generatetoaddress", blocks, _mineTo);

    /// <summary>
    /// Takes the chain's clock past <paramref name="unixTime"/>: the node's own clock is set a minute
    /// beyond it (regtest's <c>setmocktime</c>) and enough blocks are mined for the median of the
    /// last eleven to be at that time. Nothing else on a chain moves its median time past.
    /// </summary>
    public async Task PassTimeAsync(long unixTime)
    {
        await RpcAsync("setmocktime", unixTime + 60);
        await MineAsync(12);
        var tip = await Client.GetTipAsync();
        if (tip.MedianTime <= unixTime) throw new InvalidOperationException($"The chain's median time is {tip.MedianTime} after setmocktime: not past {unixTime}.");
    }

    public async Task<JsonNode?> RpcAsync(string method, params object[] parameters)
    {
        var body = new JsonObject { ["jsonrpc"] = "1.0", ["id"] = 1, ["method"] = method, ["params"] = new JsonArray(parameters.Select(p => p is string[] list ? new JsonArray(list.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()) : (JsonNode?)JsonValue.Create(p)).ToArray()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, _wallet == JsonRpcConnection.OnlyWallet ? Url : Url + "/wallet/swap") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(File.ReadAllText(CookieFile).Trim())));
        using var response = await _http.SendAsync(request);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        if (answer?["error"] is JsonObject error) throw new InvalidOperationException($"{method}: {error["message"]}");
        return answer?["result"];
    }

    public async ValueTask DisposeAsync()
    {
        try { await RpcAsync("stop"); } catch (Exception) { /* already gone */ }
        if (!_process.WaitForExit(30_000)) _process.Kill();
        _process.Dispose();
        _http.Dispose();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>
/// The swap proof on real nodes, through the same engine and the RPC chain client: a claim on
/// both sides, an early refund the node refuses, and a refund after the lock made from the
/// journal alone with no wallet behind it. First between two Blazecoin regtest chains, then
/// between Blazecoin and Litecoin regtest in both directions.
/// </summary>
public class RegtestSwapTests
{
    internal static readonly ChainProfile Blz = new("BLZ", 30, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3);
    private static readonly ChainProfile Blz2 = Blz with { Name = "BLZ2" };
    private static readonly ChainProfile Ltc = new("LTC", 150, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3);
    /// <summary>The spacing is the test's, not Bitcoin's 600 s: blocks are mined on demand, and the lock must be more than a handful of them.</summary>
    private static readonly ChainProfile Btc = new("BTC", 150, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3);
    /// <summary>A claim or refund pays 0.01 DOGE: Dogecoin's relay fee is 0.001 DOGE per 1,000 bytes.</summary>
    private static readonly ChainProfile Doge = new("DOGE", 60, MinConfirmations: 2, SpendFeeSatoshis: 1_000_000, ClaimSafetyBlocks: 3);
    /// <summary>Initiator 100 min (200 BLZ blocks, 40 LTC blocks), participant 50 min, margin 25 min.</summary>
    private static readonly SwapPolicy Policy = new(InitiatorLockSeconds: 6000, ParticipantLockSeconds: 3000, MarginSeconds: 1500);
    internal const long GiveSat = 5 * Coins.SatoshisPerCoin, GetSat = 2 * Coins.SatoshisPerCoin;

    [BlazecoinRegtestFact]
    public async Task A_swap_between_two_Blazecoin_regtest_chains_ends_with_both_claims_confirmed()
    {
        await using var a = await RegtestNode.StartBlazecoinAsync();
        await using var b = await RegtestNode.StartBlazecoinAsync();

        await SwapAndAssertBothClaimedAsync(a, Blz, b, Blz2);
    }

    [BlazecoinRegtestFact]
    public async Task On_Blazecoin_an_early_refund_is_refused_and_after_the_lock_the_journal_alone_refunds()
    {
        await using var a = await RegtestNode.StartBlazecoinAsync();
        await using var b = await RegtestNode.StartBlazecoinAsync();

        await RefundAndAssertAsync(a, Blz, b, Blz2);
    }

    [BlazecoinLitecoinRegtestTheory]
    [InlineData(true)]    // Blazecoin is given, Litecoin is received
    [InlineData(false)]   // Litecoin is given, Blazecoin is received
    public async Task A_swap_between_Blazecoin_and_Litecoin_regtest_ends_with_both_claims_confirmed(bool initiatorGivesBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var ltc = await RegtestNode.StartLitecoinAsync();

        if (initiatorGivesBlazecoin) await SwapAndAssertBothClaimedAsync(blz, Blz, ltc, Ltc);
        else await SwapAndAssertBothClaimedAsync(ltc, Ltc, blz, Blz);
    }

    [BlazecoinLitecoinRegtestTheory]
    [InlineData(true)]    // the contract being refunded is on Blazecoin
    [InlineData(false)]   // ... on Litecoin
    public async Task Against_Litecoin_an_early_refund_is_refused_and_after_the_lock_the_journal_alone_refunds(bool refundOnBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var ltc = await RegtestNode.StartLitecoinAsync();

        if (refundOnBlazecoin) await RefundAndAssertAsync(blz, Blz, ltc, Ltc);
        else await RefundAndAssertAsync(ltc, Ltc, blz, Blz);
    }

    [BlazecoinAndRegtestTheory(RegtestDaemons.Bitcoin)]
    [InlineData(true)]    // Blazecoin is given, Bitcoin is received
    [InlineData(false)]   // Bitcoin is given, Blazecoin is received
    public async Task A_swap_between_Blazecoin_and_Bitcoin_regtest_ends_with_both_claims_confirmed(bool initiatorGivesBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var btc = await RegtestNode.StartBitcoinAsync();

        if (initiatorGivesBlazecoin) await SwapAndAssertBothClaimedAsync(blz, Blz, btc, Btc);
        else await SwapAndAssertBothClaimedAsync(btc, Btc, blz, Blz);
    }

    [BlazecoinAndRegtestTheory(RegtestDaemons.Bitcoin)]
    [InlineData(true)]    // the contract being refunded is on Blazecoin
    [InlineData(false)]   // ... on Bitcoin
    public async Task Against_Bitcoin_an_early_refund_is_refused_and_after_the_lock_the_journal_alone_refunds(bool refundOnBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var btc = await RegtestNode.StartBitcoinAsync();

        if (refundOnBlazecoin) await RefundAndAssertAsync(blz, Blz, btc, Btc);
        else await RefundAndAssertAsync(btc, Btc, blz, Blz);
    }

    [BlazecoinAndRegtestTheory(RegtestDaemons.Dogecoin)]
    [InlineData(true)]    // Blazecoin is given, Dogecoin is received
    [InlineData(false)]   // Dogecoin is given, Blazecoin is received
    public async Task A_swap_between_Blazecoin_and_Dogecoin_regtest_ends_with_both_claims_confirmed(bool initiatorGivesBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var doge = await RegtestNode.StartDogecoinAsync();

        if (initiatorGivesBlazecoin) await SwapAndAssertBothClaimedAsync(blz, Blz, doge, Doge);
        else await SwapAndAssertBothClaimedAsync(doge, Doge, blz, Blz);
    }

    [BlazecoinAndRegtestTheory(RegtestDaemons.Dogecoin)]
    [InlineData(true)]    // the contract being refunded is on Blazecoin
    [InlineData(false)]   // ... on Dogecoin
    public async Task Against_Dogecoin_an_early_refund_is_refused_and_after_the_lock_the_journal_alone_refunds(bool refundOnBlazecoin)
    {
        await using var blz = await RegtestNode.StartBlazecoinAsync();
        await using var doge = await RegtestNode.StartDogecoinAsync();

        if (refundOnBlazecoin) await RefundAndAssertAsync(blz, Blz, doge, Doge);
        else await RefundAndAssertAsync(doge, Doge, blz, Blz);
    }

    /// <summary>What each real node says about the timelock rule, once its regtest chain is set up.</summary>
    [BlazecoinAndRegtestTheory(RegtestDaemons.Bitcoin)]
    [InlineData("BTC")]
    public Task Bitcoin_reports_the_timelock_rule_as_a_block_rule(string _) => AssertReportsTheRuleAsync(RegtestNode.StartBitcoinAsync);

    [BlazecoinAndRegtestTheory(RegtestDaemons.Dogecoin)]
    [InlineData("DOGE")]
    public Task Dogecoin_reports_the_timelock_rule_as_a_block_rule(string _) => AssertReportsTheRuleAsync(RegtestNode.StartDogecoinAsync);

    private static async Task AssertReportsTheRuleAsync(Func<Task<RegtestNode>> start)
    {
        await using var node = await start();
        Assert.True(await node.Client.EnforcesTimelocksAsync());
    }

    // ---- the two scenarios, for any pair of chains ----

    /// <summary>Alice gives on <paramref name="give"/> and gets on <paramref name="get"/>; Bob the reverse.</summary>
    /// <summary>
    /// Audit 2026-12-17, on real nodes. The side that claims first does not use the tool for its claim: it puts
    /// one more push in front of the claim's own and has the transaction mined. A block takes it (in P2SH a
    /// clean stack is a relay rule only). The other side must still read the secret from that claim and take
    /// its coins; before the fix it parked, and the first side could have gone on to take its refund as well.
    /// </summary>
    [BlazecoinRegtestFact]
    public async Task A_claim_mined_with_an_extra_push_in_front_still_gives_the_other_side_the_secret()
    {
        await using var a = await RegtestNode.StartBlazecoinAsync();
        await using var b = await RegtestNode.StartBlazecoinAsync();
        using var folders = new TempFolders();
        var chains = Chains(a.Access(Blz), b.Access(Blz2));
        var (aliceJournal, bobJournal) = (new FileSwapJournal(folders.Alice), new FileSwapJournal(folders.Bob));
        var (alice, bob) = (new SwapEngine(aliceJournal, chains, new LocalKeySigner(), Policy), new SwapEngine(bobJournal, chains, new LocalKeySigner(), Policy));
        var (aliceTalks, bobTalks) = (new SwapNegotiator(aliceJournal, chains, new LocalKeySigner()), new SwapNegotiator(bobJournal, chains, new LocalKeySigner()));

        var proposal = await aliceTalks.ProposeAsync("BLZ", GiveSat, "BLZ2", GetSat);
        aliceTalks.Deliver(await bobTalks.AcceptAsync(proposal));
        var id = proposal.SwapId;

        // Both sides use the tool until Bob's contract is on its chain and Alice has been told where.
        for (var round = 0; round < 30 && !(bobJournal.Load(id)!.Record.Step == SwapStep.Funded && aliceJournal.Load(id)!.Record.Theirs.HasOutpoint); round++)
        {
            await alice.AdvanceAsync(id);
            if (aliceTalks.OurContractNotice(id) is { } fromAlice && !bobJournal.Load(id)!.Record.Theirs.HasOutpoint) bobTalks.Deliver(fromAlice);
            await bob.AdvanceAsync(id);
            if (bobTalks.OurContractNotice(id) is { } fromBob && !aliceJournal.Load(id)!.Record.Theirs.HasOutpoint) aliceTalks.Deliver(fromBob);
            await a.MineAsync();
            await b.MineAsync();
        }
        var aliceEntry = aliceJournal.Load(id)!;
        Assert.Equal(SwapStep.Funded, bobJournal.Load(id)!.Record.Step);
        Assert.Equal(SwapStep.Funded, aliceEntry.Record.Step);       // she has not claimed through the tool
        Assert.True(aliceEntry.Record.Theirs.HasOutpoint);
        await b.MineAsync(2);

        // From here Alice's tool is never run again. Her claim of Bob's contract, as the tool would sign it,
        // with one push put in front. The signature does not cover the input's script, so it still holds.
        var claim = new SwapTransactions(new LocalKeySigner()).Claim(aliceEntry.Record, aliceEntry.Secrets, GetSat, Blz2.SpendFeeSatoshis, aliceEntry.Secrets.SecretHex!);
        claim.Inputs[0].ScriptSig = new Script(Op.GetPushOp(new byte[] { 0x42 }).ToBytes().Concat(claim.Inputs[0].ScriptSig.ToBytes()).ToArray());
        Assert.Equal(6, claim.Inputs[0].ScriptSig.ToOps().Count());
        var mined = await b.RpcAsync("generateblock", (string)(await b.RpcAsync("getnewaddress"))!, new[] { claim.ToHex() });
        var block = await b.RpcAsync("getblock", (string)mined!["hash"]!);
        Assert.Contains(claim.GetHash().ToString(), block!["tx"]!.AsArray().Select(t => (string?)t).ToList());   // a block took it

        // Bob's tool, alone: it reads the secret from that claim and claims Alice's contract.
        for (var round = 0; round < 20 && bobJournal.Load(id)!.Record.IsOpen; round++)
        {
            await bob.AdvanceAsync(id);
            await a.MineAsync();
            await b.MineAsync();
        }
        var bobRecord = bobJournal.Load(id)!.Record;
        Assert.True(bobRecord is { Step: SwapStep.Completed, Outcome: SwapOutcome.Claimed }, $"Bob: {bobRecord.Step} {bobRecord.Outcome} {bobRecord.LastNote} {bobRecord.ParkedReason}");
        Assert.Null(bobRecord.ParkedReason);
        Assert.Equal(aliceEntry.Secrets.SecretHex, bobRecord.RevealedSecretHex);
        await AssertPaidAsync(a, bobRecord.Theirs.SpendTxId!, GiveSat - Blz.SpendFeeSatoshis, bobRecord.Theirs.PayoutScriptHex!);
    }

    internal static async Task SwapAndAssertBothClaimedAsync(RegtestNode give, ChainProfile giveProfile, RegtestNode get, ChainProfile getProfile,
        long giveSat = GiveSat, long getSat = GetSat)
    {
        using var folders = new TempFolders();
        var chains = Chains(give.Access(giveProfile), get.Access(getProfile));
        var aliceJournal = new FileSwapJournal(folders.Alice);
        var bobJournal = new FileSwapJournal(folders.Bob);
        var alice = new SwapEngine(aliceJournal, chains, new LocalKeySigner(), Policy);
        var bob = new SwapEngine(bobJournal, chains, new LocalKeySigner(), Policy);
        var aliceTalks = new SwapNegotiator(aliceJournal, chains, new LocalKeySigner());
        var bobTalks = new SwapNegotiator(bobJournal, chains, new LocalKeySigner());

        var proposal = await aliceTalks.ProposeAsync(giveProfile.Name, giveSat, getProfile.Name, getSat);
        aliceTalks.Deliver(await bobTalks.AcceptAsync(proposal));
        var id = proposal.SwapId;

        for (var round = 0; round < 30 && (aliceJournal.Load(id)!.Record.IsOpen || bobJournal.Load(id)!.Record.IsOpen); round++)
        {
            await alice.AdvanceAsync(id);
            if (aliceTalks.OurContractNotice(id) is { } fromAlice && !bobJournal.Load(id)!.Record.Theirs.HasOutpoint) bobTalks.Deliver(fromAlice);
            await bob.AdvanceAsync(id);
            if (bobTalks.OurContractNotice(id) is { } fromBob && !aliceJournal.Load(id)!.Record.Theirs.HasOutpoint) aliceTalks.Deliver(fromBob);
            await give.MineAsync();
            await get.MineAsync();
        }

        var (aliceRecord, bobRecord) = (aliceJournal.Load(id)!.Record, bobJournal.Load(id)!.Record);
        Assert.True(aliceRecord is { Step: SwapStep.Completed, Outcome: SwapOutcome.Claimed }, $"Alice: {aliceRecord.Step} {aliceRecord.Outcome} {aliceRecord.LastNote} {aliceRecord.ParkedReason}");
        Assert.True(bobRecord is { Step: SwapStep.Completed, Outcome: SwapOutcome.Claimed }, $"Bob: {bobRecord.Step} {bobRecord.Outcome} {bobRecord.LastNote} {bobRecord.ParkedReason}");
        // Each claim's output is in the other chain's UTXO set, paying that side's wallet script.
        await AssertPaidAsync(get, aliceRecord.Theirs.SpendTxId!, getSat - getProfile.SpendFeeSatoshis, aliceRecord.Theirs.PayoutScriptHex!);
        await AssertPaidAsync(give, bobRecord.Theirs.SpendTxId!, giveSat - giveProfile.SpendFeeSatoshis, bobRecord.Theirs.PayoutScriptHex!);
        // And the wallets see them as their own.
        Assert.NotNull(await get.RpcAsync("gettransaction", aliceRecord.Theirs.SpendTxId!));
        Assert.NotNull(await give.RpcAsync("gettransaction", bobRecord.Theirs.SpendTxId!));
    }

    /// <summary>Alice funds on <paramref name="give"/>; the other side never does.</summary>
    internal static async Task RefundAndAssertAsync(RegtestNode give, ChainProfile giveProfile, RegtestNode get, ChainProfile getProfile,
        long giveSat = GiveSat, long getSat = GetSat)
    {
        using var folders = new TempFolders();
        var journal = new FileSwapJournal(folders.Alice);
        var chains = Chains(give.Access(giveProfile), get.Access(getProfile));
        var alice = new SwapEngine(journal, chains, new LocalKeySigner(), Policy);
        var aliceTalks = new SwapNegotiator(journal, chains, new LocalKeySigner());

        // First, a swap given up before anything is sent: the node's wallet reserves coins for the
        // signed funding transaction, and abandoning the swap must make the node let go of them.
        var givenUp = await aliceTalks.ProposeAsync(giveProfile.Name, giveSat, getProfile.Name, getSat);
        aliceTalks.Deliver(new SwapAcceptance(givenUp.SwapId, Encoders.Hex.EncodeData(new Key().PubKey.Hash.ToBytes())));
        await alice.StepAsync(givenUp.SwapId);   // one step: the funding is signed and written down, not sent
        Assert.Equal(SwapStep.FundingPrepared, journal.Load(givenUp.SwapId)!.Record.Step);
        Assert.NotEmpty((await give.RpcAsync("listlockunspent"))!.AsArray());
        var abandoned = await alice.AbandonAsync(givenUp.SwapId);
        Assert.Contains("back in the wallet", abandoned.What);
        Assert.Empty((await give.RpcAsync("listlockunspent"))!.AsArray());
        Assert.Equal((SwapStep.Completed, SwapOutcome.Abandoned), (journal.Load(givenUp.SwapId)!.Record.Step, journal.Load(givenUp.SwapId)!.Record.Outcome));

        var proposal = await aliceTalks.ProposeAsync(giveProfile.Name, giveSat, getProfile.Name, getSat);
        aliceTalks.Deliver(new SwapAcceptance(proposal.SwapId, Encoders.Hex.EncodeData(new Key().PubKey.Hash.ToBytes())));
        var id = proposal.SwapId;
        await alice.AdvanceAsync(id);
        await give.MineAsync(3);
        await alice.AdvanceAsync(id);
        var entry = journal.Load(id)!;
        Assert.Equal(SwapStep.Funded, entry.Record.Step);

        // An early refund, built by hand with the journal's key: the node must refuse it.
        var lockTime = entry.Record.Ours.Terms()!.LockTime;
        var now = (await give.Client.GetTipAsync()).MedianTime;
        // The lock is a clock time, the policy's length after the chain's clock at funding.
        Assert.InRange(lockTime, now + Policy.InitiatorLockSeconds - 600, now + Policy.InitiatorLockSeconds + 600);
        var refused = await give.Client.BroadcastAsync(HandMadeRefund(entry, giveProfile, lockTime, giveSat).ToHex());
        Assert.Equal(BroadcastStatus.Rejected, refused.Status);
        Assert.Contains("non-final", refused.Detail);

        // The same refund with an earlier lock time on it is final, but the script refuses it.
        var refusedByScript = await give.Client.BroadcastAsync(HandMadeRefund(entry, giveProfile, (uint)(now - 1), giveSat).ToHex());
        Assert.Equal(BroadcastStatus.Rejected, refusedByScript.Status);
        Assert.Contains("Locktime", refusedByScript.Detail);

        // "Restore": a new process that has the journal folder and nodes with NO wallet behind them.
        var restored = new SwapEngine(new FileSwapJournal(folders.Alice), Chains(give.AccessWithoutWallet(giveProfile), get.AccessWithoutWallet(getProfile)), new LocalKeySigner(), Policy);
        await restored.AdvanceAsync(id);
        Assert.Equal(SwapStep.Funded, journal.Load(id)!.Record.Step);   // the lock is not reached: still waiting

        // Blocks alone do not open it: a hundred of them later the chain's clock has hardly moved.
        await give.MineAsync(100);
        await restored.AdvanceAsync(id);
        Assert.Equal(SwapStep.Funded, journal.Load(id)!.Record.Step);

        await give.PassTimeAsync(lockTime);
        for (var round = 0; round < 6 && journal.Load(id)!.Record.IsOpen; round++)
        {
            await restored.AdvanceAsync(id);
            await give.MineAsync();
        }

        var record = journal.Load(id)!.Record;
        Assert.True(record is { Step: SwapStep.Completed, Outcome: SwapOutcome.Refunded }, $"{record.Step} {record.Outcome} {record.LastNote} {record.ParkedReason}");
        await AssertPaidAsync(give, record.Ours.SpendTxId!, giveSat - giveProfile.SpendFeeSatoshis, record.Ours.PayoutScriptHex!);
    }

    private static Transaction HandMadeRefund(SwapEntry entry, ChainProfile profile, uint lockTime, long giveSat)
    {
        var (leg, signer, contract) = (entry.Record.Ours, new LocalKeySigner(), entry.Record.Ours.ContractScript());
        var refund = HtlcContract.BuildRefund(leg.Outpoint(), giveSat, leg.PayoutScript(), profile.SpendFeeSatoshis, lockTime);
        HtlcContract.AttachRefund(refund, contract, signer.Sign(entry.Secrets, SwapKey.Refund, HtlcContract.SignatureHash(refund, contract)), signer.PublicKey(entry.Secrets, SwapKey.Refund));
        return refund;
    }

    private static Dictionary<string, ChainAccess> Chains(ChainAccess a, ChainAccess b) => new() { [a.Profile.Name] = a, [b.Profile.Name] = b };

    private static async Task AssertPaidAsync(RegtestNode node, string txId, long satoshis, string scriptHex)
    {
        var output = await node.RpcAsync("gettxout", txId, 0);
        Assert.NotNull(output);
        Assert.Equal(satoshis, Coins.ToSatoshis(decimal.Parse(output!["value"]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)));
        Assert.Equal(scriptHex, (string)output["scriptPubKey"]!["hex"]!);
    }

    private sealed class TempFolders : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "blzswap-journals-" + Guid.NewGuid().ToString("N"));
        public string Alice => Path.Combine(_root, "alice");
        public string Bob => Path.Combine(_root, "bob");
        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }
}

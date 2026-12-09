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

/// <summary>
/// One regtest node in its own temporary data folder, on its own ports, connected to nobody: a
/// chain of its own. It never reads or writes any other data folder.
/// </summary>
public sealed class RegtestNode : IAsyncDisposable
{
    private readonly Process _process;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly string _dataDir;
    private string _mineTo = "";

    private RegtestNode(Process process, string dataDir, int rpcPort)
    {
        _process = process;
        _dataDir = dataDir;
        Url = $"http://127.0.0.1:{rpcPort}";
        CookieFile = Path.Combine(dataDir, "regtest", ".cookie");
    }

    public string Url { get; }
    public string CookieFile { get; }
    private JsonRpcConnection Rpc => new(_http, new RpcSettings(Url, CookieFile));
    public RpcChainClient Client => new(Rpc);
    /// <summary>The node with its wallet.</summary>
    public ChainAccess Access(ChainProfile profile) => new(profile, Client, new RpcFundingWallet(Rpc, "swap", fundingFeeRate: 10));
    /// <summary>The same node with NO wallet behind it: it can be read and broadcast to, and that is all.</summary>
    public ChainAccess AccessWithoutWallet(ChainProfile profile) => new(profile, Client, new RpcFundingWallet(Rpc, "no-such-wallet"));

    /// <summary>Starts a node on the daemon named by <paramref name="daemonVariable"/>, with a wallet, and runs <paramref name="prepare"/> on it.</summary>
    private static async Task<RegtestNode> StartAsync(string daemonVariable, Func<RegtestNode, Task> prepare)
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "blzswap-regtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        var (port, rpcPort) = (FreePort(), FreePort());
        var process = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable(daemonVariable)!)
        {
            Arguments = $"-regtest -datadir=\"{dataDir}\" -port={port} -rpcport={rpcPort} -connect=0 -listen=0 -dnsseed=0 -server=1 -fallbackfee=0.0001 -printtoconsole=0",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var node = new RegtestNode(process, dataDir, rpcPort);
        try
        {
            for (var i = 0; ; i++)
            {
                try { await node.RpcAsync("getblockcount"); break; }
                catch (Exception) when (i < 120 && !process.HasExited) { await Task.Delay(500); }
            }
            await node.RpcAsync("createwallet", "swap");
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

    public Task MineAsync(int blocks = 1) => RpcAsync("generatetoaddress", blocks, _mineTo);

    public async Task<JsonNode?> RpcAsync(string method, params object[] parameters)
    {
        var body = new JsonObject { ["jsonrpc"] = "1.0", ["id"] = 1, ["method"] = method, ["params"] = new JsonArray(parameters.Select(p => JsonValue.Create(p)).ToArray<JsonNode?>()) };
        using var request = new HttpRequestMessage(HttpMethod.Post, Url + "/wallet/swap") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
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
    private static readonly ChainProfile Blz = new("BLZ", 30, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3);
    private static readonly ChainProfile Blz2 = Blz with { Name = "BLZ2" };
    private static readonly ChainProfile Ltc = new("LTC", 150, MinConfirmations: 2, SpendFeeSatoshis: 10_000, ClaimSafetyBlocks: 3);
    /// <summary>Initiator 100 min (200 BLZ blocks, 40 LTC blocks), participant 50 min, margin 25 min.</summary>
    private static readonly SwapPolicy Policy = new(InitiatorLockSeconds: 6000, ParticipantLockSeconds: 3000, MarginSeconds: 1500);
    private const long GiveSat = 5 * Coins.SatoshisPerCoin, GetSat = 2 * Coins.SatoshisPerCoin;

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

    // ---- the two scenarios, for any pair of chains ----

    /// <summary>Alice gives on <paramref name="give"/> and gets on <paramref name="get"/>; Bob the reverse.</summary>
    private static async Task SwapAndAssertBothClaimedAsync(RegtestNode give, ChainProfile giveProfile, RegtestNode get, ChainProfile getProfile)
    {
        using var folders = new TempFolders();
        var chains = Chains(give.Access(giveProfile), get.Access(getProfile));
        var aliceJournal = new FileSwapJournal(folders.Alice);
        var bobJournal = new FileSwapJournal(folders.Bob);
        var alice = new SwapEngine(aliceJournal, chains, new LocalKeySigner(), Policy);
        var bob = new SwapEngine(bobJournal, chains, new LocalKeySigner(), Policy);
        var aliceTalks = new SwapNegotiator(aliceJournal, chains, new LocalKeySigner());
        var bobTalks = new SwapNegotiator(bobJournal, chains, new LocalKeySigner());

        var proposal = await aliceTalks.ProposeAsync(giveProfile.Name, GiveSat, getProfile.Name, GetSat);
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
        await AssertPaidAsync(get, aliceRecord.Theirs.SpendTxId!, GetSat - getProfile.SpendFeeSatoshis, aliceRecord.Theirs.PayoutScriptHex!);
        await AssertPaidAsync(give, bobRecord.Theirs.SpendTxId!, GiveSat - giveProfile.SpendFeeSatoshis, bobRecord.Theirs.PayoutScriptHex!);
        // And the wallets see them as their own.
        Assert.NotNull(await get.RpcAsync("gettransaction", aliceRecord.Theirs.SpendTxId!));
        Assert.NotNull(await give.RpcAsync("gettransaction", bobRecord.Theirs.SpendTxId!));
    }

    /// <summary>Alice funds on <paramref name="give"/>; the other side never does.</summary>
    private static async Task RefundAndAssertAsync(RegtestNode give, ChainProfile giveProfile, RegtestNode get, ChainProfile getProfile)
    {
        using var folders = new TempFolders();
        var journal = new FileSwapJournal(folders.Alice);
        var chains = Chains(give.Access(giveProfile), get.Access(getProfile));
        var alice = new SwapEngine(journal, chains, new LocalKeySigner(), Policy);
        var aliceTalks = new SwapNegotiator(journal, chains, new LocalKeySigner());

        var proposal = await aliceTalks.ProposeAsync(giveProfile.Name, GiveSat, getProfile.Name, GetSat);
        aliceTalks.Deliver(new SwapAcceptance(proposal.SwapId, Encoders.Hex.EncodeData(new Key().PubKey.Hash.ToBytes())));
        var id = proposal.SwapId;
        await alice.AdvanceAsync(id);
        await give.MineAsync(3);
        await alice.AdvanceAsync(id);
        var entry = journal.Load(id)!;
        Assert.Equal(SwapStep.Funded, entry.Record.Step);

        // An early refund, built by hand with the journal's key: the node must refuse it.
        var lockHeight = entry.Record.Ours.Terms()!.LockHeight;
        var refused = await give.Client.BroadcastAsync(HandMadeRefund(entry, giveProfile, lockHeight).ToHex());
        Assert.Equal(BroadcastStatus.Rejected, refused.Status);
        Assert.Contains("non-final", refused.Detail);

        // The same refund with an earlier lock time on it is final, but the script refuses it.
        var refusedByScript = await give.Client.BroadcastAsync(HandMadeRefund(entry, giveProfile, (uint)await give.Client.GetHeightAsync()).ToHex());
        Assert.Equal(BroadcastStatus.Rejected, refusedByScript.Status);
        Assert.Contains("Locktime", refusedByScript.Detail);

        // "Restore": a new process that has the journal folder and nodes with NO wallet behind them.
        var restored = new SwapEngine(new FileSwapJournal(folders.Alice), Chains(give.AccessWithoutWallet(giveProfile), get.AccessWithoutWallet(getProfile)), new LocalKeySigner(), Policy);
        await restored.AdvanceAsync(id);
        Assert.Equal(SwapStep.Funded, journal.Load(id)!.Record.Step);   // the lock is not reached: still waiting

        await give.MineAsync((int)(lockHeight - await give.Client.GetHeightAsync()));
        for (var round = 0; round < 6 && journal.Load(id)!.Record.IsOpen; round++)
        {
            await restored.AdvanceAsync(id);
            await give.MineAsync();
        }

        var record = journal.Load(id)!.Record;
        Assert.True(record is { Step: SwapStep.Completed, Outcome: SwapOutcome.Refunded }, $"{record.Step} {record.Outcome} {record.LastNote} {record.ParkedReason}");
        await AssertPaidAsync(give, record.Ours.SpendTxId!, GiveSat - giveProfile.SpendFeeSatoshis, record.Ours.PayoutScriptHex!);
    }

    private static Transaction HandMadeRefund(SwapEntry entry, ChainProfile profile, uint lockTime)
    {
        var (leg, signer, contract) = (entry.Record.Ours, new LocalKeySigner(), entry.Record.Ours.ContractScript());
        var refund = HtlcContract.BuildRefund(leg.Outpoint(), GiveSat, leg.PayoutScript(), profile.SpendFeeSatoshis, lockTime);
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

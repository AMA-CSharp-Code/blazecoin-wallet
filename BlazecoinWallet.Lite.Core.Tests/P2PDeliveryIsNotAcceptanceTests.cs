using System.Net;
using System.Net.Sockets;
using BlazecoinWallet.Lite;
using BlazecoinWallet.Lite.Data;
using NBitcoin;
using NBitcoin.Protocol;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty report received 2026-12-03 ("lite wallet reports a send as successful on a single gateway's
/// 'duplicate' claim, with no proof it was delivered"). The claim as written was fixed on 2026-11-09
/// (<see cref="P2PFallbackTests"/>: a lone gateway's word is backed by a direct push to network nodes, and the
/// receipt is marked unconfirmed when no node takes it). These tests cover what was left: what the REAL
/// <see cref="P2PBroadcaster"/> counts as "a node took it", and the receipt that used to be built on it. They use a real socket and a real protocol
/// handshake against a node on loopback that receives the transaction and then does nothing with it, which is
/// what a Core-lineage node does with a transaction it will not accept (no reject message since Core 0.20).
/// Nothing from the reporter's proof of concept is used.
/// </summary>
public class P2PDeliveryIsNotAcceptanceTests : IDisposable
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    private readonly NodeServer _node;
    private readonly string _endpoint;
    private int _transactionsReceived;

    public P2PDeliveryIsNotAcceptanceTests()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        _endpoint = $"127.0.0.1:{port}";
        _node = new NodeServer(BlazecoinNetwork.Instance, internalPort: port) { AllowLocalPeers = true };
        _node.LocalEndpoint = new IPEndPoint(IPAddress.Loopback.MapToIPv6(), port);
        _node.ExternalEndpoint = new IPEndPoint(IPAddress.Loopback.MapToIPv6(), port);
        // The node answers the handshake and pings (NBitcoin's defaults). It takes the transaction's bytes
        // and drops them: it never stores, announces or relays the transaction.
        _node.NodeAdded += (_, peer) => peer.MessageReceived += (_, m) =>
        {
            if (m.Message.Payload is TxPayload) Interlocked.Increment(ref _transactionsReceived);
        };
        _node.Listen();
    }

    public void Dispose() => _node.Dispose();

    private static string SomeTransactionHex()
    {
        var tx = BlazecoinNetwork.Instance.CreateTransaction();
        tx.Inputs.Add(new OutPoint(uint256.One, 0));               // spends a coin that does not exist
        tx.Outputs.Add(Money.Coins(1), new Key().PubKey.Hash.ScriptPubKey);
        return tx.ToHex();
    }

    /// <summary>The broadcaster's answer means "the node read my bytes", not "the node accepted my transaction".</summary>
    [Fact]
    public async Task A_node_that_reads_the_transaction_and_drops_it_is_reported_as_having_taken_it()
    {
        var acceptedBy = await new P2PBroadcaster().TryBroadcastAsync(
            SomeTransactionHex(), [_endpoint], TimeSpan.FromSeconds(10));

        Assert.Equal(1, Volatile.Read(ref _transactionsReceived));  // the node did read it
        // The endpoint comes back although the transaction spends a coin that does not exist and the node kept
        // nothing: the broadcaster reports DELIVERY. That is why no receipt may rest on it (the test below).
        Assert.Equal(_endpoint, acceptedBy);
    }

    // ── the same thing seen from the receipt ─────────────────────────────────────────────

    private sealed class MemoryVault : ISeedVault
    {
        public string? Stored;
        public Task<bool> HasWalletAsync() => Task.FromResult(Stored != null);
        public Task SaveMnemonicAsync(string m) { Stored = m; return Task.CompletedTask; }
        public Task<string?> LoadMnemonicAsync() => Task.FromResult(Stored);
        public Task ClearAsync() { Stored = null; return Task.CompletedTask; }
    }

    /// <summary>One gateway, nobody to back it, and its only answer to a send is "already known".</summary>
    private sealed class LoneGatewayClaimingDuplicate : ILiteWalletData
    {
        public bool SupportsHistory => true;
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) =>
            Task.FromResult<LiteAddressSummary?>(null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LiteChainUtxo>>(
                [new LiteChainUtxo(new string('7', 64), 0, 10_000_000, 3, 100, false)]);   // a coin that is not on any chain
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public bool SupportsChainVerification => false;
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<LiteBroadcastResult> BroadcastAsync(string hex, CancellationToken ct = default) =>
            Task.FromResult(LiteBroadcastResult.Fail("txn-already-known", BroadcastFailureKind.Duplicate, uncorroborated: true));
    }

    /// <summary>
    /// The receipt for a send that only one gateway vouches for ("already known"), where the one network node
    /// the wallet reaches reads the transaction and drops it. Nothing was delivered anywhere.
    /// </summary>
    [Fact]
    public async Task A_lone_duplicate_claim_plus_a_node_that_dropped_the_transaction_is_a_receipt_marked_unconfirmed()
    {
        var svc = new LiteWalletService(new MemoryVault(), new LoneGatewayClaimingDuplicate(), new P2PBroadcaster(), [_endpoint]);
        await svc.RestoreWalletAsync(TestMnemonic);
        var destination = LiteHdWallet.Restore(TestMnemonic).GetReceiveAddress(5);

        var result = await svc.SendAsync(destination, 1_000_000);

        Assert.Equal(1, Volatile.Read(ref _transactionsReceived));  // the wallet did push it to the node itself
        Assert.True(result.Success);
        Assert.Equal(64, result.TxId!.Length);                       // the wallet's own id, never the gateway's
        // Was a plain success until 2026-12-03, because the push "was taken".
        Assert.True(result.Unconfirmed);
    }
}

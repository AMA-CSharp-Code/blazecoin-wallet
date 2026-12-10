using System.Globalization;
using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// The chain client for a Bitcoin-family node: it reads and it broadcasts, and uses no wallet.
/// It serves <c>blazecoind</c> and <c>litecoind</c> alike: what differs between coins is the
/// <see cref="ChainProfile"/>, not this code. It needs no transaction index: an output is read
/// with <c>gettxout</c>, and a spend is found in the mempool or by reading blocks from the
/// swap's starting height.
/// </summary>
public sealed class RpcChainClient(JsonRpcConnection rpc) : IChainClient
{
    /// <summary>Blocks behind the tip that are read again each time, in case the chain was reorganised.</summary>
    private const int RescanDepth = 30;
    /// <summary>The node's code for "already in the chain".</summary>
    private const int AlreadyInChain = -27;
    /// <summary>The node's code for a method it does not have.</summary>
    private const int MethodNotFound = -32601;

    private readonly Dictionary<string, long> _scannedTo = [];
    /// <summary>False once the node has said it has no <c>gettxspendingprevout</c> (nodes older than Bitcoin Core 24, such as Litecoin Core 0.21).</summary>
    private bool _hasSpendingPrevout = true;
    /// <summary>False once the node has refused <c>getblock</c> with transactions in full (nodes older than Bitcoin Core 0.16, such as Dogecoin Core 1.14).</summary>
    private bool _hasFullBlocks = true;

    public async Task<long> GetHeightAsync(CancellationToken ct = default) =>
        (await rpc.CallAsync("getblockcount", [], ct))!.GetValue<long>();

    public async Task<bool> EnforcesTimelocksAsync(CancellationToken ct = default)
    {
        JsonNode? deployments;
        try
        {
            deployments = (await rpc.CallAsync("getdeploymentinfo", [], ct) as JsonObject)?["deployments"];
        }
        catch (RpcException e) when (e.Code == MethodNotFound)
        {
            // Nodes older than Bitcoin Core 23 (Litecoin Core 0.21) list the same under getblockchaininfo.
            deployments = (await rpc.CallAsync("getblockchaininfo", [], ct) as JsonObject)?["softforks"];
        }
        // BIP65 is CHECKLOCKTIMEVERIFY. Anything in a shape not listed here is a no.
        return deployments switch
        {
            // Bitcoin Core 0.19 and later: a table by name; "active" is for the next block.
            JsonObject table => table["bip65"] is JsonObject bip65 && IsTrue(bip65["active"]),
            // Before that (Dogecoin Core 1.14): a list; "reject" says blocks without the rule are refused.
            JsonArray list => list.Any(entry =>
                entry is JsonObject fork
                && fork["id"] is JsonValue id && id.TryGetValue<string>(out var name) && name == "bip65"
                && fork["reject"] is JsonObject reject && IsTrue(reject["status"])),
            _ => false,
        };
    }

    private static bool IsTrue(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var yes) && yes;

    public async Task<LegView> ObserveAsync(string txId, int vout, long scanFromHeight, CancellationToken ct = default)
    {
        var height = await GetHeightAsync(ct);

        var unspent = await rpc.CallAsync("gettxout", [txId, vout, true], ct);
        if (unspent is not null)
        {
            return new LegView(height, OutputStatus.Unspent,
                unspent["confirmations"]!.GetValue<int>(),
                Coins.ToSatoshis(decimal.Parse(unspent["value"]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)),
                (string)unspent["scriptPubKey"]!["hex"]!);
        }

        // Not unspent: spent in the mempool, spent in a block, or never there.
        var spend = await FindSpendInMempoolAsync(txId, vout, ct) ?? await FindSpendInBlocksAsync(txId, vout, scanFromHeight, height, ct);
        return spend is null ? new LegView(height, OutputStatus.NotSeen) : new LegView(height, OutputStatus.Spent, Spend: spend);
    }

    public async Task<BroadcastResult> BroadcastAsync(string rawTxHex, CancellationToken ct = default)
    {
        try
        {
            await rpc.CallAsync("sendrawtransaction", [rawTxHex], ct);
            return new(BroadcastStatus.Accepted);
        }
        catch (RpcException e) when (e.Code == AlreadyInChain || e.Message.Contains("already", StringComparison.OrdinalIgnoreCase))
        {
            // Also "txn-already-in-mempool" and "txn-already-known": already relayed.
            return new(BroadcastStatus.AlreadyKnown, e.Message);
        }
        catch (RpcException e)
        {
            return new(BroadcastStatus.Rejected, e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // No answer. The node may have taken it: the caller reads the chain, it does not guess.
            return new(BroadcastStatus.Unknown, e.Message);
        }
    }

    private async Task<SpendView?> FindSpendInMempoolAsync(string txId, int vout, CancellationToken ct)
    {
        if (_hasSpendingPrevout)
        {
            try
            {
                var answer = await rpc.CallAsync("gettxspendingprevout", [new JsonArray(new JsonObject { ["txid"] = txId, ["vout"] = vout })], ct);
                if ((string?)answer?[0]?["spendingtxid"] is not { } spender) return null;
                return new SpendView(spender, (string)(await rpc.CallAsync("getrawtransaction", [spender], ct))!, 0);
            }
            catch (RpcException e) when (e.Code == MethodNotFound)
            {
                _hasSpendingPrevout = false;
            }
        }

        // The older way: read every transaction in the mempool. Slower, same answer.
        foreach (var id in (await rpc.CallAsync("getrawmempool", [], ct))!.AsArray())
        {
            JsonNode? tx;
            try { tx = await rpc.CallAsync("getrawtransaction", [(string)id!, true], ct); }
            catch (RpcException) { continue; }   // left the mempool between the two calls
            foreach (var input in tx!["vin"]!.AsArray())
                if ((string?)input!["txid"] == txId && (int?)input["vout"] == vout)
                    return new SpendView((string)tx["txid"]!, (string)tx["hex"]!, 0);
        }
        return null;
    }

    private async Task<SpendView?> FindSpendInBlocksAsync(string txId, int vout, long scanFromHeight, long tip, CancellationToken ct)
    {
        var key = $"{txId}:{vout}";
        for (var h = Math.Max(Math.Max(scanFromHeight, _scannedTo.GetValueOrDefault(key)), 0); h <= tip; h++)
        {
            var hash = (string)(await rpc.CallAsync("getblockhash", [h], ct))!;
            foreach (var tx in await TransactionsOfBlockAsync(hash, ct))
                foreach (var input in tx!["vin"]!.AsArray())
                    if ((string?)input!["txid"] == txId && (int?)input["vout"] == vout)
                        return new SpendView((string)tx["txid"]!, (string)tx["hex"]!, (int)(tip - h + 1));
        }
        _scannedTo[key] = Math.Max(scanFromHeight, tip - RescanDepth);
        return null;
    }

    /// <summary>
    /// A block's transactions, decoded. Current nodes give them with the block. Older ones
    /// (Dogecoin Core 1.14) give only the ids, and each transaction is then read by id, which
    /// needs the node's transaction index (<c>txindex=1</c>). A transaction the node cannot give
    /// is an error, never skipped: a skipped one could be the spend being looked for.
    /// </summary>
    private async Task<IEnumerable<JsonNode?>> TransactionsOfBlockAsync(string hash, CancellationToken ct)
    {
        if (_hasFullBlocks)
        {
            try
            {
                return (await rpc.CallAsync("getblock", [hash, 2], ct))!["tx"]!.AsArray();
            }
            catch (RpcException e) when (e.Message.Contains("boolean", StringComparison.OrdinalIgnoreCase))
            {
                // The second argument is a yes/no on this node: it has no "transactions in full".
                _hasFullBlocks = false;
            }
        }

        var transactions = new List<JsonNode?>();
        foreach (var id in (await rpc.CallAsync("getblock", [hash, true], ct))!["tx"]!.AsArray())
        {
            try
            {
                transactions.Add(await rpc.CallAsync("getrawtransaction", [(string)id!, true], ct));
            }
            catch (RpcException e)
            {
                throw new InvalidOperationException(
                    $"This node cannot give transaction {(string)id!} of block {hash} ({e.Message}). A node this old needs txindex=1 to be read for swaps.", e);
            }
        }
        return transactions;
    }
}

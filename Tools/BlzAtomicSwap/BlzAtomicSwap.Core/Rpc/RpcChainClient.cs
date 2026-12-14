using System.Globalization;
using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// The chain client for a Bitcoin-family node: it reads and it broadcasts, and uses no wallet.
/// It serves <c>blazecoind</c> and <c>litecoind</c> alike: what differs between coins is the
/// <see cref="ChainProfile"/>, and what differs between node versions is the
/// <see cref="NodeDialect"/>, not this code. It needs no transaction index on a current node: an
/// output is read with <c>gettxout</c>, and a spend is found in the mempool or by reading blocks
/// from the swap's starting height.
/// </summary>
/// <param name="dialect">The node's dialect, when one is shared with the funding wallet; otherwise this client learns it for itself.</param>
public sealed class RpcChainClient(JsonRpcConnection rpc, NodeDialect? dialect = null) : IChainClient
{
    /// <summary>Blocks behind the tip that are read again each time, in case the chain was reorganised.</summary>
    private const int RescanDepth = 30;

    private readonly NodeDialect _dialect = dialect ?? new NodeDialect(rpc);
    private readonly Dictionary<string, long> _scannedTo = [];

    public Task<ChainTip> GetTipAsync(CancellationToken ct = default) => _dialect.TipAsync(ct);

    public async Task<bool> EnforcesTimelocksAsync(CancellationToken ct = default)
    {
        var deployments = await _dialect.SoftForksAsync(ct);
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
        var tip = await GetTipAsync(ct);
        var height = tip.Height;

        var unspent = await rpc.CallAsync("gettxout", [txId, vout, true], ct);
        if (unspent is not null)
        {
            return new LegView(height, OutputStatus.Unspent,
                unspent["confirmations"]!.GetValue<int>(),
                Coins.ToSatoshis(decimal.Parse(unspent["value"]!.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)),
                (string)unspent["scriptPubKey"]!["hex"]!, MedianTime: tip.MedianTime);
        }

        // Not unspent: spent in the mempool, spent in a block, or never there.
        var spend = await FindSpendInMempoolAsync(txId, vout, ct) ?? await FindSpendInBlocksAsync(txId, vout, scanFromHeight, height, ct);
        return spend is null
            ? new LegView(height, OutputStatus.NotSeen, MedianTime: tip.MedianTime)
            : new LegView(height, OutputStatus.Spent, Spend: spend, MedianTime: tip.MedianTime);
    }

    public async Task<BroadcastResult> BroadcastAsync(string rawTxHex, CancellationToken ct = default)
    {
        try
        {
            await rpc.CallAsync("sendrawtransaction", [rawTxHex], ct);
            return new(BroadcastStatus.Accepted);
        }
        catch (RpcException e) when (NodeDialect.IsAlreadyKnown(e))
        {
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

    private async Task<SpendView?> FindSpendInMempoolAsync(string txId, int vout, CancellationToken ct) =>
        await _dialect.SpendInMempoolAsync(txId, vout, ct) is { } spender ? View(spender, 0) : null;

    private static SpendView View(SpendingTransaction spender, int confirmations) =>
        new(spender.TxId, spender.Hex, confirmations, spender.ScriptSigHex, spender.OutputScriptsHex);

    private async Task<SpendView?> FindSpendInBlocksAsync(string txId, int vout, long scanFromHeight, long tip, CancellationToken ct)
    {
        var key = $"{txId}:{vout}";
        for (var h = Math.Max(Math.Max(scanFromHeight, _scannedTo.GetValueOrDefault(key)), 0); h <= tip; h++)
        {
            var hash = (string)(await rpc.CallAsync("getblockhash", [h], ct))!;
            foreach (var tx in await _dialect.TransactionsOfBlockAsync(hash, ct))
                if (SpendingTransaction.From(tx, txId, vout) is { } spender)
                    return View(spender, (int)(tip - h + 1));
        }
        _scannedTo[key] = Math.Max(scanFromHeight, tip - RescanDepth);
        return null;
    }
}

using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// A transaction found spending an output: its id, its raw hex and, as the node itself decoded
/// them, the script of the input that spends the output and the scripts its outputs pay.
/// </summary>
public sealed record SpendingTransaction(string TxId, string Hex, string? ScriptSigHex, IReadOnlyList<string> OutputScriptsHex)
{
    /// <summary>From a node's decoded transaction, or null when it does not spend that output.</summary>
    public static SpendingTransaction? From(JsonNode? tx, string spentTxId, int spentVout)
    {
        if (tx?["vin"] is not JsonArray inputs) return null;
        foreach (var input in inputs)
        {
            if ((string?)input?["txid"] != spentTxId || (int?)input["vout"] != spentVout) continue;
            var outputs = (tx["vout"] as JsonArray ?? [])
                .Select(o => (string?)o?["scriptPubKey"]?["hex"]).Where(h => h is not null).Select(h => h!).ToList();
            return new SpendingTransaction((string)tx["txid"]!, (string)tx["hex"]!, (string?)input["scriptSig"]?["hex"], outputs);
        }
        return null;
    }
}

/// <summary>
/// What differs between the node versions this tool talks to, and nothing else. Every call is
/// tried the current way first; when the node says it does not have it, the older way is used
/// and remembered, so one node is asked the wrong way once. A new quirk of a node is one edit
/// here: <see cref="RpcChainClient"/> and <see cref="RpcFundingWallet"/> hold none.
/// <para>The older ways are those of a Bitcoin Core 0.14 code base (Dogecoin Core 1.14) and of
/// Bitcoin Core 0.21 (Litecoin Core 0.21).</para>
/// </summary>
public sealed class NodeDialect(JsonRpcConnection rpc)
{
    private bool _outputsAsList = true;
    private bool _hasSignWithWallet = true;
    private bool _hasAddressInfo = true;
    private bool _hasDeploymentInfo = true;
    private bool _hasSpendingPrevout = true;
    private bool _hasFullBlocks = true;

    /// <summary>An unsigned transaction with no inputs and one output paying <paramref name="coins"/> to <paramref name="address"/>.</summary>
    public async Task<string> CreateUnfundedAsync(string address, decimal coins, CancellationToken ct)
    {
        if (_outputsAsList)
        {
            try
            {
                return (string)(await rpc.CallAsync("createrawtransaction", [new JsonArray(), new JsonArray(new JsonObject { [address] = coins })], ct))!;
            }
            catch (RpcException e) when (e.Code == RpcErrorCodes.WrongType)
            {
                // Before Bitcoin Core 0.17 the outputs were one object, not a list of them.
                var older = (string)(await rpc.CallAsync("createrawtransaction", [new JsonArray(), new JsonObject { [address] = coins }], ct))!;
                _outputsAsList = false;
                return older;
            }
        }
        return (string)(await rpc.CallAsync("createrawtransaction", [new JsonArray(), new JsonObject { [address] = coins }], ct))!;
    }

    /// <summary>The wallet's answer to signing <paramref name="rawTxHex"/> with its own keys (<c>hex</c> and <c>complete</c>).</summary>
    public async Task<JsonNode?> SignWithWalletAsync(string wallet, string rawTxHex, CancellationToken ct)
    {
        if (_hasSignWithWallet)
        {
            try
            {
                return await rpc.CallWalletAsync(wallet, "signrawtransactionwithwallet", [rawTxHex], ct);
            }
            catch (RpcException e) when (e.Code == RpcErrorCodes.MethodNotFound)
            {
                _hasSignWithWallet = false;
            }
        }
        // Before Bitcoin Core 0.17 one call signed with the wallet's keys.
        return await rpc.CallWalletAsync(wallet, "signrawtransaction", [rawTxHex], ct);
    }

    /// <summary>The script (hex) that <paramref name="address"/> of this wallet pays to.</summary>
    public async Task<string> ScriptOfAddressAsync(string wallet, string address, CancellationToken ct)
    {
        if (_hasAddressInfo)
        {
            try
            {
                return (string)(await rpc.CallWalletAsync(wallet, "getaddressinfo", [address], ct))!["scriptPubKey"]!;
            }
            catch (RpcException e) when (e.Code == RpcErrorCodes.MethodNotFound)
            {
                _hasAddressInfo = false;
            }
        }
        // Before Bitcoin Core 0.17 validateaddress gave the script.
        return (string)(await rpc.CallWalletAsync(wallet, "validateaddress", [address], ct))!["scriptPubKey"]!;
    }

    /// <summary>
    /// The node's account of its soft forks, in whichever shape it has: a table by name (Bitcoin
    /// Core 0.19 and later) or a list (before that). Null when the node gives none.
    /// </summary>
    public async Task<JsonNode?> SoftForksAsync(CancellationToken ct)
    {
        if (_hasDeploymentInfo)
        {
            try
            {
                return (await rpc.CallAsync("getdeploymentinfo", [], ct) as JsonObject)?["deployments"];
            }
            catch (RpcException e) when (e.Code == RpcErrorCodes.MethodNotFound)
            {
                _hasDeploymentInfo = false;
            }
        }
        // Nodes older than Bitcoin Core 23 (Litecoin Core 0.21) list the same under getblockchaininfo.
        return (await rpc.CallAsync("getblockchaininfo", [], ct) as JsonObject)?["softforks"];
    }

    /// <summary>
    /// The chain's height and its median time past (the clock lock times are held to). Both are in
    /// <c>getblockchaininfo</c> on every node of the family; one that leaves the median time out is
    /// asked for the tip's header.
    /// </summary>
    public async Task<ChainTip> TipAsync(CancellationToken ct)
    {
        var info = await rpc.CallAsync("getblockchaininfo", [], ct);
        var height = info!["blocks"]!.GetValue<long>();
        if (info["mediantime"] is JsonValue median) return new ChainTip(height, median.GetValue<long>());

        var header = await rpc.CallAsync("getblockheader", [(string)info["bestblockhash"]!], ct);
        return new ChainTip(height, header!["mediantime"]!.GetValue<long>());
    }

    /// <summary>The transaction in the mempool that spends this output, or null when none does.</summary>
    public async Task<SpendingTransaction?> SpendInMempoolAsync(string txId, int vout, CancellationToken ct)
    {
        if (_hasSpendingPrevout)
        {
            try
            {
                var answer = await rpc.CallAsync("gettxspendingprevout", [new JsonArray(new JsonObject { ["txid"] = txId, ["vout"] = vout })], ct);
                if ((string?)answer?[0]?["spendingtxid"] is not { } spender) return null;
                return SpendingTransaction.From(await rpc.CallAsync("getrawtransaction", [spender, true], ct), txId, vout)
                    ?? throw new InvalidOperationException($"The node names {spender} as the spender of {txId}:{vout}, but that transaction does not spend it.");
            }
            catch (RpcException e) when (e.Code == RpcErrorCodes.MethodNotFound)
            {
                // Nodes older than Bitcoin Core 24, such as Litecoin Core 0.21.
                _hasSpendingPrevout = false;
            }
        }

        // The older way: read every transaction in the mempool. Slower, same answer.
        foreach (var id in (await rpc.CallAsync("getrawmempool", [], ct))!.AsArray())
        {
            JsonNode? tx;
            try { tx = await rpc.CallAsync("getrawtransaction", [(string)id!, true], ct); }
            catch (RpcException) { continue; }   // left the mempool between the two calls
            if (SpendingTransaction.From(tx, txId, vout) is { } spend) return spend;
        }
        return null;
    }

    /// <summary>
    /// Whether the node refused a transaction because it has it already (in its mempool or in the
    /// chain), which for the sender is a success. The code says so for the chain; for the mempool
    /// the node gives its general "rejected" code with a reason, and the reason is one of two
    /// fixed identifiers of the protocol, not a sentence.
    /// </summary>
    public static bool IsAlreadyKnown(RpcException refusal) =>
        refusal.Code == RpcErrorCodes.AlreadyInChain
        || (refusal.Code == RpcErrorCodes.Rejected
            && (refusal.Message.Contains("txn-already-in-mempool", StringComparison.Ordinal) || refusal.Message.Contains("txn-already-known", StringComparison.Ordinal)));

    /// <summary>
    /// A block's transactions, decoded. Current nodes give them with the block. Older ones
    /// (Dogecoin Core 1.14, where the second argument of <c>getblock</c> is a yes/no) give only
    /// the ids, and each transaction is then read by id, which needs the node's transaction index
    /// (<c>txindex=1</c>). A transaction the node cannot give is an error, never skipped: a
    /// skipped one could be the spend being looked for.
    /// <para>The node is judged by its error code, not by the words of its message: it refused
    /// the argument, and it then gave the same block the older way. Only both together are
    /// remembered, so a block that cannot be read at all (pruned, or damaged) stays an error and
    /// does not put a current node on the slow path.</para>
    /// </summary>
    public async Task<IReadOnlyList<JsonNode?>> TransactionsOfBlockAsync(string hash, CancellationToken ct)
    {
        JsonArray ids;
        if (_hasFullBlocks)
        {
            try
            {
                return (await rpc.CallAsync("getblock", [hash, 2], ct))!["tx"]!.AsArray().ToList();
            }
            catch (RpcException refusal) when (RpcErrorCodes.IsArgumentRefusal(refusal.Code))
            {
                try
                {
                    ids = (await rpc.CallAsync("getblock", [hash, true], ct))!["tx"]!.AsArray();
                }
                catch (RpcException)
                {
                    // The block cannot be read either way: the first answer is the one to report.
                    throw refusal;
                }
                _hasFullBlocks = false;
            }
        }
        else
        {
            ids = (await rpc.CallAsync("getblock", [hash, true], ct))!["tx"]!.AsArray();
        }

        var transactions = new List<JsonNode?>();
        foreach (var id in ids)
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

using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// The funding wallet on a Bitcoin-family node: one named wallet that pays into contracts and
/// receives what claims and refunds pay out. It never broadcasts. What differs between node
/// versions is not here: it is in the <see cref="NodeDialect"/>.
/// </summary>
/// <param name="wallet">The wallet's name, or <see cref="JsonRpcConnection.OnlyWallet"/> on a node with a single unnamed wallet.</param>
/// <param name="fundingFeeRate">Fee rate for the funding transaction in satoshis per virtual byte; null lets the wallet choose.</param>
/// <param name="dialect">The node's dialect, when one is shared with the chain client; otherwise this wallet learns it for itself.</param>
public sealed class RpcFundingWallet(JsonRpcConnection rpc, string wallet, decimal? fundingFeeRate = null, NodeDialect? dialect = null) : IFundingWallet
{
    /// <summary>Satoshis per virtual byte to coins per 1,000 virtual bytes: x 1,000 / 100,000,000.</summary>
    private const decimal CoinsPerKvbPerSatPerVb = 0.00001m;
    /// <summary>How long the release of reserved coins may take. It runs after a failure, so it has a limit of its own.</summary>
    private static readonly TimeSpan ReleaseLimit = TimeSpan.FromSeconds(15);

    private readonly NodeDialect _dialect = dialect ?? new NodeDialect(rpc);

    public async Task<string> PrepareFundingAsync(string contractHex, long amountSat, CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallAsync("decodescript", [contractHex], ct))!["p2sh"]!;
        var unfunded = await _dialect.CreateUnfundedAsync(address, Coins.FromSatoshis(amountSat), ct);

        var options = new JsonObject { ["lockUnspents"] = true };
        // "feeRate" (coins per 1,000 bytes) is the option every node in the family has; "fee_rate" is newer.
        if (fundingFeeRate is { } rate) options["feeRate"] = rate * CoinsPerKvbPerSatPerVb;
        var funded = (string)(await rpc.CallWalletAsync(wallet, "fundrawtransaction", [unfunded, options], ct))!["hex"]!;

        // From here the wallet holds coins reserved for this transaction. If it is not signed, nothing
        // will ever spend them, and the node would keep them reserved until it restarts: give them back.
        try
        {
            var signed = await _dialect.SignWithWalletAsync(wallet, funded, ct);
            if (signed!["complete"]?.GetValue<bool>() != true)
                throw new InvalidOperationException("The wallet could not sign the funding transaction (is it locked?).");
            return (string)signed["hex"]!;
        }
        catch
        {
            await ReleaseFundingAsync(funded, CancellationToken.None);
            throw;
        }
    }

    public async Task<string> NewPayoutScriptAsync(CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallWalletAsync(wallet, "getnewaddress", [], ct))!;
        return await _dialect.ScriptOfAddressAsync(wallet, address, ct);
    }

    /// <summary>
    /// Unlocks the coins <c>fundrawtransaction</c> reserved for a transaction that will not be sent.
    /// Every input of the funding transaction is one of them: it was built with none. This never
    /// throws: where it is called after a failure, that failure is the error to show. If the node
    /// cannot be reached the coins stay reserved until it restarts, and the answer is false. It has
    /// a time limit of its own, so a caller that has already given up does not stop it.
    /// </summary>
    public async Task<bool> ReleaseFundingAsync(string rawTxHex, CancellationToken ct = default)
    {
        using var limit = new CancellationTokenSource(ReleaseLimit);
        try
        {
            var decoded = await rpc.CallAsync("decoderawtransaction", [rawTxHex], limit.Token);
            var coins = new JsonArray();
            foreach (var input in decoded!["vin"]!.AsArray())
                coins.Add(new JsonObject { ["txid"] = (string)input!["txid"]!, ["vout"] = (int)input["vout"]! });
            if (coins.Count > 0)
                await rpc.CallWalletAsync(wallet, "lockunspent", [true, coins], limit.Token);
            return true;
        }
        catch (Exception e) when (e is RpcException or HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }
}

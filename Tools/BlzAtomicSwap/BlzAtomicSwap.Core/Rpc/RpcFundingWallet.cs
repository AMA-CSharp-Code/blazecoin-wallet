using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// The funding wallet on a Bitcoin-family node: one named wallet that pays into contracts and
/// receives what claims and refunds pay out. It never broadcasts. It also serves older nodes
/// (a Bitcoin Core 0.14 code base such as Dogecoin Core 1.14): where a call has an older name
/// the node says "no such method" and the older one is used.
/// </summary>
/// <param name="wallet">The wallet's name, or <see cref="JsonRpcConnection.OnlyWallet"/> on a node with a single unnamed wallet.</param>
/// <param name="fundingFeeRate">Fee rate for the funding transaction in satoshis per virtual byte; null lets the wallet choose.</param>
public sealed class RpcFundingWallet(JsonRpcConnection rpc, string wallet, decimal? fundingFeeRate = null) : IFundingWallet
{
    /// <summary>The node's code for a method it does not have.</summary>
    private const int MethodNotFound = -32601;
    /// <summary>The node's code for an argument of the wrong kind.</summary>
    private const int WrongType = -3;
    /// <summary>Satoshis per virtual byte to coins per 1,000 virtual bytes: x 1,000 / 100,000,000.</summary>
    private const decimal CoinsPerKvbPerSatPerVb = 0.00001m;

    public async Task<string> PrepareFundingAsync(string contractHex, long amountSat, CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallAsync("decodescript", [contractHex], ct))!["p2sh"]!;
        string unfunded;
        try
        {
            unfunded = (string)(await rpc.CallAsync("createrawtransaction",
                [new JsonArray(), new JsonArray(new JsonObject { [address] = Coins.FromSatoshis(amountSat) })], ct))!;
        }
        catch (RpcException e) when (e.Code == WrongType)
        {
            // Before Bitcoin Core 0.17 the outputs were one object, not a list of them.
            unfunded = (string)(await rpc.CallAsync("createrawtransaction",
                [new JsonArray(), new JsonObject { [address] = Coins.FromSatoshis(amountSat) }], ct))!;
        }

        var options = new JsonObject { ["lockUnspents"] = true };
        // "feeRate" (coins per 1,000 bytes) is the option every node in the family has; "fee_rate" is newer.
        if (fundingFeeRate is { } rate) options["feeRate"] = rate * CoinsPerKvbPerSatPerVb;
        var funded = (string)(await rpc.CallWalletAsync(wallet, "fundrawtransaction", [unfunded, options], ct))!["hex"]!;

        JsonNode? signed;
        try
        {
            signed = await rpc.CallWalletAsync(wallet, "signrawtransactionwithwallet", [funded], ct);
        }
        catch (RpcException e) when (e.Code == MethodNotFound)
        {
            // Before Bitcoin Core 0.17 one call signed with the wallet's keys.
            signed = await rpc.CallWalletAsync(wallet, "signrawtransaction", [funded], ct);
        }
        if (signed!["complete"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("The wallet could not sign the funding transaction (is it locked?).");
        return (string)signed["hex"]!;
    }

    public async Task<string> NewPayoutScriptAsync(CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallWalletAsync(wallet, "getnewaddress", [], ct))!;
        try
        {
            return (string)(await rpc.CallWalletAsync(wallet, "getaddressinfo", [address], ct))!["scriptPubKey"]!;
        }
        catch (RpcException e) when (e.Code == MethodNotFound)
        {
            // Before Bitcoin Core 0.17 validateaddress gave the script.
            return (string)(await rpc.CallWalletAsync(wallet, "validateaddress", [address], ct))!["scriptPubKey"]!;
        }
    }
}

using System.Text.Json.Nodes;

namespace Blazecoin.AtomicSwap.Rpc;

/// <summary>
/// The funding wallet on a Bitcoin-family node: one named wallet that pays into contracts and
/// receives what claims and refunds pay out. It never broadcasts.
/// </summary>
/// <param name="fundingFeeRate">Fee rate for the funding transaction in satoshis per virtual byte; null lets the wallet choose.</param>
public sealed class RpcFundingWallet(JsonRpcConnection rpc, string wallet, decimal? fundingFeeRate = null) : IFundingWallet
{
    public async Task<string> PrepareFundingAsync(string contractHex, long amountSat, CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallAsync("decodescript", [contractHex], ct))!["p2sh"]!;
        var unfunded = (string)(await rpc.CallAsync("createrawtransaction",
            [new JsonArray(), new JsonArray(new JsonObject { [address] = Coins.FromSatoshis(amountSat) })], ct))!;

        var options = new JsonObject { ["lockUnspents"] = true };
        if (fundingFeeRate is { } rate) options["fee_rate"] = rate;
        var funded = (string)(await rpc.CallWalletAsync(wallet, "fundrawtransaction", [unfunded, options], ct))!["hex"]!;

        var signed = await rpc.CallWalletAsync(wallet, "signrawtransactionwithwallet", [funded], ct);
        if (signed!["complete"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("The wallet could not sign the funding transaction (is it locked?).");
        return (string)signed["hex"]!;
    }

    public async Task<string> NewPayoutScriptAsync(CancellationToken ct = default)
    {
        var address = (string)(await rpc.CallWalletAsync(wallet, "getnewaddress", [], ct))!;
        return (string)(await rpc.CallWalletAsync(wallet, "getaddressinfo", [address], ct))!["scriptPubKey"]!;
    }
}

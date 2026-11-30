namespace BlazecoinWallet.Lite;

/// <summary>What a "send everything" can move in ONE transaction, and what has to wait for the next.</summary>
/// <param name="Sendable">Satoshis one transaction can carry (the largest coins that fit).</param>
/// <param name="LeftBehind">Spendable satoshis that do not fit that transaction. Zero for most wallets.</param>
public sealed record LiteMaxSend(long Sendable, long LeftBehind);

/// <summary>
/// How many coins fit one standard transaction (bug-bounty report 2026-11-30). The builder refused
/// more than 26 post-quantum inputs, rightly: a BQ… input is 3,782 bytes and a transaction above
/// 100,000 bytes is not relayed. But the coins were picked with no thought for size, so a wallet
/// holding 27 or more BQ… coins could never "send everything", and an amount that needed the 27th
/// failed too. Coins are now picked to a byte budget, the same way the desktop wallet fills a
/// consolidation batch: largest first, a coin that does not fit is passed over, smaller ones may still fit.
/// </summary>
internal static class LiteTxSize
{
    /// <summary>Outpoint 36 + script length 1 + signature push (up to 74) + compressed key push 34 + sequence 4.</summary>
    public const int LegacyInput = 149;

    public const int PostQuantumInput = Pq.PqScript.InputLength;

    /// <summary>What the inputs of one transaction may add up to. The 1,000 bytes kept back cover
    /// the version, counts, lock time and both outputs many times over. It admits exactly
    /// <see cref="Pq.PqScript.MaxPqInputsPerStandardTx"/> post-quantum inputs, or 664 legacy ones.</summary>
    public const int InputBudget = Pq.PqScript.MaxStandardTxBytes - 1_000;

    public static int InputBytes(string address) => BlazecoinAddress.IsPostQuantum(address) ? PostQuantumInput : LegacyInput;

    /// <summary>Largest first into one transaction: what fits, and what is left for the next send.</summary>
    public static LiteMaxSend Fit(IEnumerable<(string Address, long Satoshis)> coins, int inputBudget = InputBudget)
    {
        long sendable = 0, left = 0;
        var bytes = 0;
        foreach (var (address, satoshis) in coins.OrderByDescending(c => c.Satoshis))
        {
            var size = InputBytes(address);
            if (bytes + size > inputBudget) { left += satoshis; continue; }
            bytes += size;
            sendable += satoshis;
        }
        return new LiteMaxSend(sendable, left);
    }
}

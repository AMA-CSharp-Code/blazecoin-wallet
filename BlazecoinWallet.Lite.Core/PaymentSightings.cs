namespace BlazecoinWallet.Lite;

/// <summary>Something new one poll shows of ONE transaction: the payment to announce, and the
/// coins it is made of, which are remembered so that it is announced once.</summary>
internal sealed record PaymentSighting(IncomingPayment Payment, IReadOnlyList<string> Outpoints);

/// <summary>
/// THE rule for what a poll's rows say about incoming payments (taken out of the watcher, which
/// keeps the timer and the memory). One announcement per transaction and poll, and it says only
/// what it can stand behind:
/// <list type="bullet">
/// <item><b>Received</b> — the transaction has a coin PROVEN on the chain
/// (<see cref="LiteOwnedUtxo.Verified"/>). The amount is the sum of the new proven coins and the
/// confirmation count is theirs. Nothing else is added.</item>
/// <item><b>Incoming, unconfirmed</b> — every row of the transaction is unconfirmed. Nothing
/// about it can be proven yet and the announcement says so (zero confirmations).</item>
/// <item><b>Nothing yet</b> — a new row claims confirmations and is not proven. The transaction
/// waits as a whole, so that it is announced once, with everything, when its coins verify; and
/// never if they never do (bug-bounty report 2026-11-06).</item>
/// </list>
/// Before (bug-bounty report 2026-12-23) every new row of a transaction was summed and the label
/// came from whichever row the gateway listed first: a made-up unconfirmed row of 500 BLZ beside
/// a genuine proven coin of 546 satoshis read "Received 500.00000546 BLZ · 1 conf". A transaction
/// is mined or it is not, so an unconfirmed row under a transaction with a proven coin is a
/// contradiction: it is not announced and not remembered. If it is real it is listed as mined on
/// a later poll, is proven, and is announced then at its proven value. That rule is the read
/// path's (<see cref="ReadPathVerification.WithoutPendingRowsOfMinedTransactions"/>), applied
/// here again to whatever rows this is handed; there is one copy of it (review of 2026-12-23).
/// </summary>
internal static class PaymentSightings
{
    public static string OutpointKey(LiteOwnedUtxo u) => Data.LiteOutpoint.Key(u.Utxo.TxId, u.Utxo.OutputIndex);

    /// <summary>Every coin a poll lists — what a session's FIRST poll records without announcing.</summary>
    public static IEnumerable<string> AllOutpoints(IEnumerable<LiteOwnedUtxo> rows) => rows.Select(OutpointKey);

    private static bool IsProven(LiteOwnedUtxo u) => u.Utxo.Confirmations > 0 && u.Verified;

    /// <summary>Confirmed by the gateway's word only: not proven, or proven and shown spent.</summary>
    private static bool IsUnprovenClaim(LiteOwnedUtxo u) => u.Utxo.Confirmations > 0 && !u.Verified;

    /// <param name="rows">One whole read of the wallet's coins.</param>
    /// <param name="seen">Whether a coin ("txid:vout") was already seen this session.</param>
    public static IReadOnlyList<PaymentSighting> Read(IEnumerable<LiteOwnedUtxo> rows, Func<string, bool> seen)
    {
        var listed = rows.ToList();
        // A transaction with a proven coin is mined: rows that call it unconfirmed are not coins.
        listed = ReadPathVerification.WithoutPendingRowsOfMinedTransactions(listed,
            listed.Where(IsProven).Select(u => u.Utxo.TxId).ToHashSet(StringComparer.OrdinalIgnoreCase));

        var sightings = new List<PaymentSighting>();
        foreach (var transaction in listed.GroupBy(u => u.Utxo.TxId, StringComparer.OrdinalIgnoreCase))
        {
            // One row per coin. A coin pays one address, so of several rows for it the proven one
            // is the coin and the others are claims about it.
            var coins = transaction
                .GroupBy(OutpointKey, StringComparer.OrdinalIgnoreCase)
                .Select(rowsOfOne => rowsOfOne.OrderByDescending(IsProven).ThenByDescending(u => u.Utxo.Confirmations).First())
                .ToList();
            var fresh = coins.Where(u => !seen(OutpointKey(u))).ToList();
            if (fresh.Count == 0) continue;
            if (fresh.Any(IsUnprovenClaim)) continue;       // waits as a whole until its coins verify

            // What is left is all of one kind: the new proven coins of a mined transaction, or the
            // rows of one that is not mined. The count is the coins' own — the lowest of them, and
            // nothing for a transaction with no proven coin, whatever its rows say.
            sightings.Add(new PaymentSighting(
                new IncomingPayment(transaction.Key, fresh[0].Address, Satoshis.Sum(fresh.Select(u => u.Utxo.Amount)),
                    fresh.All(IsProven) ? fresh.Min(u => u.Utxo.Confirmations) : 0),
                fresh.Select(OutpointKey).ToList()));
        }
        return sightings;
    }
}

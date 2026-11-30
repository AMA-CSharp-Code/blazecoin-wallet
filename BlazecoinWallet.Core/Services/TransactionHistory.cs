namespace BlazecoinWallet.Core.Services;

/// <summary>
/// What the Transactions page shows of a wallet's history, and whether that is all of it.
/// <para>The page loads at most <see cref="MaxRows"/> rows. It used to take whatever
/// <c>ListAllTransactionsAsync</c> returned as the whole history, so a wallet with more rows than
/// the cap lost its oldest ones without a word: the row count, the export and the running balance
/// (which started from zero at the oldest row LOADED) were all quietly wrong (bug-bounty report
/// 2026-11-30). The caller now asks for one row more than the cap, and this says whether there
/// was one.</para>
/// </summary>
/// <param name="Rows">The newest rows, newest first, never more than the cap.</param>
/// <param name="Truncated">True when the wallet has older rows that are not in <paramref name="Rows"/>.
/// A running balance cannot be worked out from a cut history, so the page shows none.</param>
public sealed record TransactionHistory(IReadOnlyList<Transaction> Rows, bool Truncated)
{
    /// <summary>The most rows the Transactions page loads.</summary>
    public const int MaxRows = 100_000;

    /// <summary>How many rows to ask the node for: one past the cap is enough to know the history was cut.</summary>
    public const int FetchLimit = MaxRows + 1;

    public static TransactionHistory From(IEnumerable<Transaction>? fetched, int maxRows = MaxRows)
    {
        var newestFirst = (fetched ?? []).OrderByDescending(t => t.Time).ToList();
        return newestFirst.Count > maxRows
            ? new TransactionHistory(newestFirst.GetRange(0, maxRows), Truncated: true)
            : new TransactionHistory(newestFirst, Truncated: false);
    }

    /// <summary>The balance after each row, oldest first from zero: only meaningful for a whole
    /// history, so a truncated one gets an empty table.</summary>
    public Dictionary<Transaction, decimal> RunningBalances()
    {
        var balances = new Dictionary<Transaction, decimal>(Truncated ? 0 : Rows.Count);
        if (Truncated) return balances;
        var balance = 0m;
        for (var i = Rows.Count - 1; i >= 0; i--)
        {
            balance += Rows[i].Amount + Rows[i].Fee;
            balances[Rows[i]] = balance;
        }
        return balances;
    }
}

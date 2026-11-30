using BlazecoinWallet.Core.Services;

namespace BlazecoinWallet.Core.Tests;

/// <summary>
/// <see cref="TransactionHistory"/> (bug-bounty report 2026-11-30): the Transactions page loaded at
/// most 100,000 rows and took them for the whole history, so a wallet with one row more showed a
/// running balance that began from zero at the wrong row, with nothing on the page or in the
/// export to say rows were missing.
/// </summary>
public class TransactionHistoryTests
{
    private static Transaction Row(long time, decimal amount, decimal fee = 0m) => new() { Time = time, Amount = amount, Fee = fee };

    [Fact]
    public void A_whole_history_is_not_marked_cut_and_its_balance_runs_from_the_first_row()
    {
        var oldest = Row(1, 50m);
        var send = Row(2, -20m, -0.5m);
        var newest = Row(3, 5m);

        var history = TransactionHistory.From([send, newest, oldest], maxRows: 3);   // exactly at the cap is still whole

        Assert.False(history.Truncated);
        Assert.Equal([newest, send, oldest], history.Rows);                         // newest first
        var balances = history.RunningBalances();
        Assert.Equal(50m, balances[oldest]);
        Assert.Equal(29.5m, balances[send]);
        Assert.Equal(34.5m, balances[newest]);
    }

    [Fact]
    public void One_row_past_the_cap_is_reported_and_no_balance_is_made_up()
    {
        var oldest = Row(1, 50m);                                                   // the row that used to vanish silently
        var rows = Enumerable.Range(2, 3).Select(t => Row(t, 1m)).Append(oldest).ToList();

        var history = TransactionHistory.From(rows, maxRows: 3);

        Assert.True(history.Truncated);
        Assert.Equal(3, history.Rows.Count);
        Assert.DoesNotContain(oldest, history.Rows);                                // the newest rows are the ones kept
        Assert.Empty(history.RunningBalances());                                    // was 1, 2, 3: fifty short on every row
    }

    [Fact]
    public void Nothing_fetched_is_an_empty_whole_history()
    {
        var history = TransactionHistory.From(null);

        Assert.False(history.Truncated);
        Assert.Empty(history.Rows);
        Assert.Equal(TransactionHistory.MaxRows + 1, TransactionHistory.FetchLimit);
    }
}

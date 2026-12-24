using NBitcoin;
using F = BlazecoinWallet.Lite.Tests.MinedBlockFixture;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty report 2026-12-19: a gateway listed one genuine, provable coin many times over. The
/// proof is per coin and the totals were per row, so 10 BLZ showed, was announced and was spent as
/// 1,000.
/// </summary>
public partial class ReadPathVerificationTests
{
    private static void Repeat(Gateway gw, int times, int confs = 25)
    {
        for (var i = 0; i < times; i++)
            gw.Coin(F.Receive0, i % 2 == 0 ? F.TxId(0) : F.TxId(0).ToUpperInvariant(), 0, TenBlz, confs);
    }

    [Fact]
    public async Task A_coin_listed_a_hundred_times_is_counted_once()
    {
        var w = await OpenAsync(gw => Repeat(gw, 100));

        Assert.Equal(TenBlz, await w.Service.GetSpendableAsync());                          // was 1,000 BLZ
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((TenBlz, 0L, 0L), (card.Spendable, card.Unverified, card.UnconfirmedIncoming));
        Assert.Single(await w.Service.GetAllUtxosAsync());
    }

    [Fact]
    public async Task A_coin_listed_a_hundred_times_is_announced_at_its_own_value()
    {
        var w = await OpenAsync();
        using var watcher = new IncomingPaymentWatcher(w.Service);
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += events.Add;
        await PollAsync(watcher);

        Repeat(w.Gateway, 100, confs: 3);
        await PollAsync(watcher);
        Assert.Equal(TenBlz, Assert.Single(events).AmountSatoshis);
    }

    [Fact]
    public async Task An_unconfirmed_coin_listed_twice_is_announced_at_its_own_value_too()
    {
        var w = await OpenAsync();
        using var watcher = new IncomingPaymentWatcher(w.Service);
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += events.Add;
        await PollAsync(watcher);

        Repeat(w.Gateway, 2, confs: 0);
        await PollAsync(watcher);
        Assert.Equal(TenBlz, Assert.Single(events).AmountSatoshis);
    }

    [Fact]
    public async Task A_send_for_more_than_the_one_coin_is_refused_and_nothing_is_broadcast()
    {
        var w = await OpenAsync(gw => Repeat(gw, 100));

        var sent = await w.Service.SendAsync(F.Receive1, 50 * TenBlz);

        Assert.False(sent.Success);                                                          // was "sent", from 50 copies of one input
        Assert.Contains("Insufficient", sent.Error);
        Assert.Null(w.Gateway.BroadcastHex);
    }

    [Fact]
    public async Task A_send_the_coin_covers_goes_out_with_that_input_once()
    {
        var w = await OpenAsync(gw => Repeat(gw, 100));

        await w.Service.SendAsync(F.Receive1, 100_000_000);

        Assert.Single(Transaction.Parse(w.Gateway.BroadcastHex!, BlazecoinNetwork.Instance).Inputs);
    }

    [Fact]
    public async Task Send_max_sends_the_one_coin()
    {
        var w = await OpenAsync(gw => Repeat(gw, 100));
        Assert.Equal(TenBlz, (await w.Service.GetMaxSendAsync()).Sendable);
    }

    [Fact]
    public async Task An_old_keys_coin_listed_a_hundred_times_is_recoverable_once()
    {
        var w = await OpenAsync(gw => Repeat(gw, 100));
        var wif = LiteHdWallet.Restore(F.Mnemonic).GetWif(0);

        var check = await w.Service.CheckWifAsync(wif);

        Assert.Equal(TenBlz, check.SpendableSatoshis);
        Assert.Equal(0, check.UnverifiedSatoshis);
    }

    [Fact]
    public async Task A_row_under_the_wrong_address_does_not_push_out_the_right_one()
    {
        // Receive1 is listed first with Receive0's coin: were rows matched by coin alone, the false
        // claim could win and hide real money.
        var w = await OpenAsync(gw =>
        {
            gw.Coin(F.Receive1, F.TxId(0), 0, TenBlz, confs: 99);
            gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz);
        });
        Assert.Equal(TenBlz, await w.Service.GetSpendableAsync());
    }

    [Fact]
    public async Task A_coin_listed_as_pending_and_as_mined_counts_as_mined()
    {
        // What an honest gateway can serve at the moment a block arrives.
        var w = await OpenAsync(gw => { gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 0); gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 1); });

        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((TenBlz, 0L), (card.Spendable, card.UnconfirmedIncoming));
    }

    [Fact]
    public async Task Two_outputs_of_one_transaction_are_two_coins()
    {
        var w = await OpenAsync(gw => { gw.Coin(F.Receive0, F.TxId(12), 0, 30_000_000); gw.Coin(F.Receive0, F.TxId(12), 1, 20_000_000); });
        Assert.Equal(50_000_000, await w.Service.GetSpendableAsync());
    }
}

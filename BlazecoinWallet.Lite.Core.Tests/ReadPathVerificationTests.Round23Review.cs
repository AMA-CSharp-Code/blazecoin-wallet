using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using F = BlazecoinWallet.Lite.Tests.MinedBlockFixture;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// The review of 2026-12-23 of the round-twenty-three fixes, end to end over the production read
/// path and HTTP chain (two gateways on the wire, the real client and verifier): what a read that
/// failed or was not whole says on the paths that still made a false statement of it, what it
/// may not forget, and whose coins the payment watcher's memory is of.
/// </summary>
public partial class ReadPathVerificationTests
{
    private static readonly string Receive0Key = LiteHdWallet.Restore(F.Mnemonic).GetWif(0);   // receive[0]'s own key: it holds the 10 BLZ coin

    // ════════════════════════ 3. an old key whose coins could not be read ════════════════════════

    [Theory]
    [InlineData(Fault.Http429, Fault.None)]
    [InlineData(Fault.Unreachable, Fault.Unreachable)]
    [InlineData(Fault.Http503, Fault.Http500)]
    [InlineData(Fault.NotJson, Fault.None)]
    public async Task An_old_key_whose_coins_could_not_be_read_is_not_said_to_hold_nothing(Fault a, Fault b)
    {
        var w = await OpenFaultyAsync();
        w.Fail(a, b);

        var check = await w.Service.CheckWifAsync(Receive0Key);

        Assert.True(check.Valid);                                        // the key is good…
        Assert.True(check.CoinsNotRead);                                 // …and nobody said what it holds: was a plain "0"
        Assert.Equal(LiteWalletService.KeyCoinsNotReadMessage, check.Error);
        Assert.Equal(F.Receive0, check.Address);
        Assert.Equal((0L, 0L, 0L, 0), (check.SpendableSatoshis, check.UnverifiedSatoshis, check.UnconfirmedSatoshis, check.UtxoCount));

        var sweep = await w.Service.SweepWifAsync(Receive0Key);
        Assert.False(sweep.Success);
        Assert.Equal(LiteWalletService.KeyCoinsNotReadMessage, sweep.Error);   // was "That key holds no spendable coins"
        Assert.Null(w.Wire.A.BroadcastHex);

        w.Heal();
        var read = await w.Service.CheckWifAsync(Receive0Key);
        Assert.False(read.CoinsNotRead);
        Assert.Null(read.Error);
        Assert.Equal(OldCoinA, read.SpendableSatoshis);
    }

    [Fact]
    public async Task While_the_preferred_gateway_cannot_answer_the_old_keys_coins_are_read_from_the_next()
    {
        var w = await OpenFaultyAsync();
        w.Fail(Fault.Http503);

        var check = await w.Service.CheckWifAsync(Receive0Key);

        Assert.False(check.CoinsNotRead);
        Assert.Equal(OldCoinA, check.SpendableSatoshis);
    }

    [Fact]
    public async Task A_key_that_really_holds_nothing_is_still_said_to_hold_nothing()
    {
        var w = await OpenFaultyAsync();
        var empty = new Key().GetWif(BlazecoinNetwork.Instance).ToString();

        var check = await w.Service.CheckWifAsync(empty);
        var sweep = await w.Service.SweepWifAsync(empty);

        Assert.True(check.Valid);
        Assert.False(check.CoinsNotRead);
        Assert.Null(check.Error);
        Assert.Contains("holds no spendable coins", sweep.Error);
    }

    // ════════════════════════ 4. "everything", on a read that was not whole ════════════════════════

    [Fact]
    public async Task Send_max_on_a_partial_read_says_the_read_failed_not_that_the_balance_changed()
    {
        var w = await OpenFaultyAsync();
        var reviewed = (await w.Service.GetMaxSendAsync()).Sendable;
        Assert.Equal(OldCoinA + OldCoinB, reviewed);

        w.Fail(Fault.Http429, onlyAddress: F.Receive1);                  // receive[1]'s 2.5 BLZ cannot be read
        var max = await w.Service.SendMaxAsync(F.Foreign, reviewedSatoshis: reviewed);

        Assert.False(max.Success);
        // Was "Your spendable balance changed … is now 10 BLZ". The gateway went on refusing that
        // address through every wait (this test's waits take no time), and the refusal says so.
        Assert.Contains("1 of this wallet's 2 addresses could still not be read after waiting", max.Error);
        Assert.DoesNotContain("balance changed", max.Error);
        Assert.False(max.AmountChanged);                                 // was true…
        Assert.Null(max.SpendableNow);                                   // …with 10 BLZ put up to be confirmed as everything
        Assert.Null(w.Wire.A.BroadcastHex);

        // With no figure reviewed there is nothing to compare with: the part read used to go out as "everything".
        var unreviewed = await w.Service.SendMaxAsync(F.Foreign);
        Assert.Contains("could still not be read after waiting", unreviewed.Error);
        Assert.Null(w.Wire.A.BroadcastHex);

        w.Heal();
        Assert.True((await w.Service.SendMaxAsync(F.Foreign, reviewedSatoshis: reviewed)).Success);
    }

    [Fact]
    public async Task What_send_max_can_move_says_when_it_was_worked_out_from_part_of_the_wallet()
    {
        var w = await OpenFaultyAsync();
        var whole = await w.Service.GetMaxSendAsync();
        Assert.False(whole.Incomplete);
        Assert.Equal((OldCoinA + OldCoinB, OldCoinA + OldCoinB), (whole.Sendable, whole.Spendable));

        w.Fail(Fault.Http429, onlyAddress: F.Receive1);
        var part = await w.Service.GetMaxSendAsync();
        Assert.True(part.Incomplete);                                    // was: nothing to tell 10 BLZ from the whole of it
        Assert.Equal(OldCoinA, part.Spendable);

        w.Fail(Fault.Http429);
        var none = await w.Service.GetMaxSendAsync();
        Assert.True(none.Incomplete);                                    // was a plain "spendable: 0"
        Assert.Equal(0, none.Spendable);
    }

    private static async Task<List<RememberedCoin>> RememberedAsync(IWalletStateStore store) =>
        [.. await new VerifiedCoinLedger(store).LoadAsync(LiteHdWallet.Restore(F.Mnemonic))];

    [Fact]
    public async Task A_partial_read_does_not_forget_the_proofs_of_the_addresses_it_did_not_read()
    {
        var w = await OpenFaultyAsync();
        await w.Service.GetAllUtxosAsync();
        Assert.Equal(new[] { F.TxId(0), F.TxId(10) }.Order(), (await RememberedAsync(w.Store)).Select(c => c.TxId).Order());

        // receive[1] cannot be read. On receive[0], which can, the 10 BLZ coin is gone and a new one is proven.
        w.Fail(Fault.Http429, onlyAddress: F.Receive1);
        w.Wire.A.Coins[F.Receive0] = [];
        w.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 3);
        await w.Service.GetAllUtxosAsync();

        // Was the new coin alone: receive[1]'s proof was dropped by a read that never reached it.
        // What the read DID reach and did not find is forgotten, as a whole read forgets it.
        Assert.Equal(new[] { F.TxId(9), F.TxId(10) }.Order(), (await RememberedAsync(w.Store)).Select(c => c.TxId).Order());

        // A later session over the same store, where the proof for receive[1]'s coin can no longer be fetched.
        var later = await OpenFaultyAsync(w.Store);
        later.Wire.A.Coins[F.Receive0] = [];
        later.Wire.B.Coins[F.Receive0] = [];
        later.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 3);
        later.Wire.A.Withheld.Add(F.TxId(10));
        later.Wire.B.Withheld.Add(F.TxId(10));
        Assert.Equal(OldCoinB + 1 * Blz, await later.Service.GetSpendableAsync());   // was 2.5 BLZ short: "not verified yet"
    }

    [Fact]
    public async Task A_sessions_first_read_being_partial_keeps_what_an_earlier_session_remembered()
    {
        var store = new InMemoryWalletStateStore();
        var first = await OpenFaultyAsync(store);
        await first.Service.GetAllUtxosAsync();

        var second = await OpenFaultyAsync(store);
        second.Fail(Fault.Http429, onlyAddress: F.Receive1);             // the new session never gets to read receive[1]
        await second.Service.GetAllUtxosAsync();
        await second.Service.GetAllUtxosAsync();

        Assert.Equal(new[] { F.TxId(0), F.TxId(10) }.Order(), (await RememberedAsync(store)).Select(c => c.TxId).Order());   // was the 10 BLZ alone
    }

    [Fact]
    public async Task A_whole_read_still_forgets_a_coin_that_is_no_longer_listed()
    {
        var w = await OpenFaultyAsync();
        await w.Service.GetAllUtxosAsync();

        w.Wire.A.Coins[F.Receive1] = [];                                 // receive[1]'s coin is spent: gone from a whole read
        w.Wire.B.Coins[F.Receive1] = [];
        await w.Service.GetAllUtxosAsync();

        Assert.Equal(F.TxId(0), Assert.Single(await RememberedAsync(w.Store)).TxId);
    }

    // ════════════════════════ 2. totals of rows a gateway made up ════════════════════════

    [Fact]
    public async Task Rows_that_would_overflow_a_total_show_as_the_most_there_is_and_break_nothing()
    {
        // Each row is an amount a coin could have; sixty of them are more than 64 bits hold.
        var w = await OpenAsync(gw =>
        {
            gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 120);
            for (var i = 0; i < 60; i++) gw.Coin(F.Receive0, new string('a', 62) + i.ToString("x2"), 0, Satoshis.Most, confs: 0);
            for (var i = 0; i < 60; i++) gw.Coin(F.Receive0, new string('b', 62) + i.ToString("x2"), 0, Satoshis.Most, confs: 9);
        });
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;

        await w.Service.GetBalanceBreakdownAsync();                      // was a figure wrapped round 64 bits, here already
        await w.Service.WhenVerificationIdleAsync();                     // the made-up rows are the largest, so they are checked first
        var card = await w.Service.GetBalanceBreakdownAsync();

        Assert.Equal(TenBlz, card.Spendable);
        Assert.Equal(Satoshis.Most, card.UnconfirmedIncoming);
        Assert.Equal(Satoshis.Most, card.Unverified);
        Assert.Equal(TenBlz, await w.Service.GetSpendableAsync());
        var send = await w.Service.SendAsync(F.Receive1, 20 * Blz);
        Assert.Contains("Insufficient spendable balance: 10 BLZ available", send.Error);
        await PollAsync(watcher);
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_gateway_that_lists_an_amount_no_coin_can_have_has_not_answered()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 120));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);
        Assert.Equal(TenBlz, await w.Service.GetSpendableAsync());

        // The reviewer's rows: two unconfirmed outputs of one transaction at the largest 64-bit number.
        w.Gateway.Coin(F.Receive0, FakeTxId, 0, long.MaxValue, confs: 0);
        w.Gateway.Coin(F.Receive0, FakeTxId, 1, long.MaxValue, confs: 0);

        var read = await w.Service.ReadAllUtxosAsync();
        Assert.False(read.Complete);                                     // the whole listing is no listing
        Assert.Equal([F.Receive0], read.UnreadAddresses);
        Assert.True((await w.Service.GetBalanceBreakdownAsync()).Incomplete);
        for (var i = 0; i < 3; i++) await PollAsync(watcher);            // was an OverflowException that ended the watcher
        Assert.Empty(events);

        w.Gateway.Coins[F.Receive0] = [];
        w.Gateway.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 121);
        w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        await PollAsync(watcher);
        Assert.Equal(F.TxId(9), Assert.Single(events).TxId);             // and the watcher is alive
    }

    [Fact]
    public async Task History_rows_of_one_transaction_net_to_no_more_than_there_is()
    {
        var w = await OpenAsync(gw => gw.Used(F.Receive1));
        w.Gateway.Row(F.Receive0, FakeTxId, Satoshis.Most);
        w.Gateway.Row(F.Receive1, FakeTxId, Satoshis.Most);
        w.Gateway.Row(F.Receive0, new string('d', 64), -Satoshis.Most);
        w.Gateway.Row(F.Receive1, new string('d', 64), -Satoshis.Most);

        var rows = await w.Service.GetHistoryAsync();

        Assert.Equal(Satoshis.Most, rows.Single(r => r.TxId == FakeTxId).Amount);              // was 2 × as much, on its way to wrapping
        Assert.Equal(-Satoshis.Most, rows.Single(r => r.TxId != FakeTxId).Amount);
    }

    // ════════════════════════ 5. the watcher, when reads are seldom whole ════════════════════════

    [Fact]
    public async Task A_session_whose_first_reads_miss_an_address_still_announces_and_never_the_old_coins()
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;

        w.Fail(Fault.Http429, onlyAddress: F.Receive1);                  // receive[1] is refused from the first poll on
        await PollAsync(watcher);
        await PollAsync(watcher);
        w.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);          // a payment to the address that can be read
        await PollAsync(watcher);

        // Was nothing, for as long as one address failed: no baseline, so no announcement, ever.
        Assert.Equal((F.TxId(9), 1 * Blz), (Assert.Single(events).TxId, events[0].AmountSatoshis));

        w.Heal();                                                        // receive[1] is read for the first time
        await PollAsync(watcher);
        await PollAsync(watcher);
        Assert.Single(events);                                           // its old 2.5 BLZ is recorded, not "received"
    }

    [Fact]
    public async Task A_first_read_that_reached_nothing_is_no_baseline_and_the_first_reads_after_it_announce_nothing_old()
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;

        w.Fail(Fault.Http429);                                           // every address refused
        await PollAsync(watcher);
        w.Fail(Fault.Http429, onlyAddress: F.Receive0);                  // then receive[1] answers…
        await PollAsync(watcher);
        w.Fail(Fault.Http429, onlyAddress: F.Receive1);                  // …then receive[0] does, and receive[1] does not
        await PollAsync(watcher);
        w.Heal();
        await PollAsync(watcher);

        Assert.Empty(events);                                            // both old coins met a first read, in turn, in silence
        w.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        await PollAsync(watcher);
        Assert.Equal(F.TxId(9), Assert.Single(events).TxId);
    }

    /// <summary>Counts the requests the wallet makes of its gateway, by kind.</summary>
    private sealed class CountingGateway(Gateway inner) : DelegatingHandler(inner)
    {
        public int Total;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Total);
            return base.SendAsync(request, ct);
        }
    }

    [Fact]
    public async Task One_minute_on_the_home_page_costs_fourteen_reads_an_address()
    {
        // MEASURED, to be raised apart from this fix (review of 2026-12-23): the gateway allows 240
        // reads a minute, so past seventeen addresses the Home page alone is refused some of its reads.
        // Home refreshes every 15 s — the address summary, the coins, the history: one request an
        // address each — and the watcher reads the coins every 30 s.
        const int addresses = 10;
        var gateway = new Gateway();
        var wallet = LiteHdWallet.Restore(F.Mnemonic);
        for (var i = 0; i < addresses; i++) gateway.Used(wallet.GetReceiveAddress(i));
        var counting = new CountingGateway(gateway);
        var indexer = new IndexerDataService(new HttpClient(counting) { BaseAddress = new Uri("https://gw.test/") }, NullLogger<IndexerDataService>.Instance);
        var service = GatewayWallet(indexer, new InMemoryWalletStateStore(), () => DateTime.UtcNow, guardOnClock: false);
        await service.RestoreWalletAsync(F.Mnemonic);
        Assert.Equal(addresses, service.RevealedCount);
        using var watcher = new IncomingPaymentWatcher(service);

        async Task<int> CountAsync(Func<Task> work) { var before = counting.Total; await work(); return counting.Total - before; }
        var homeRefresh = await CountAsync(async () =>
        {
            await service.GetSummaryAsync();
            await service.GetBalanceBreakdownAsync();
            await service.GetHistoryAsync();
        });
        var watcherPoll = await CountAsync(() => PollAsync(watcher));
        var sendPage = await CountAsync(() => service.GetMaxSendAsync());
        var isActive = await CountAsync(() => service.IsPqActivatedAsync());

        Assert.Equal(3 * addresses, homeRefresh);
        Assert.Equal(addresses, watcherPoll);
        Assert.Equal(14 * addresses, 4 * homeRefresh + 2 * watcherPoll);    // a minute of Home: 14 an address; 240 / 14 = 17 addresses
        Assert.Equal(addresses, sendPage);                               // the Send page's figures: one read of the coins (it made two)
        Assert.Equal(0, isActive);                                       // asking whether the fork is active reads nothing (it could read every address)
    }

    // ════════════════════════ 6. whose coins the watcher has seen ════════════════════════

    [Fact]
    public async Task After_forget_and_restore_the_watcher_starts_from_the_restored_wallets_own_baseline()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 120));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);                                        // the wallet's baseline
        var before = w.Service.WalletSession;

        // "Forget wallet" (the web head's button), and the phrase restored: the watcher is never stopped.
        await w.Service.ForgetDeviceWalletAsync();
        Assert.False(w.Service.IsUnlocked);
        w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 40);    // a coin the restored wallet simply has
        await w.Service.RestoreWalletAsync(F.Mnemonic);
        Assert.NotEqual(before, w.Service.WalletSession);

        await PollAsync(watcher);
        await PollAsync(watcher);
        Assert.Empty(events);                                            // was "Received 1 BLZ · 40 conf": new to the FORGOTTEN wallet's memory

        w.Gateway.Coin(F.Receive0, F.TxId(1), 0, 900_000_000, confs: 1);
        await PollAsync(watcher);
        Assert.Equal(F.TxId(1), Assert.Single(events).TxId);
    }

    [Fact]
    public async Task Every_change_of_the_unlocked_wallet_is_a_new_session()
    {
        var w = await OpenAsync();
        var sessions = new List<int> { w.Service.WalletSession };
        void Changed() { Assert.DoesNotContain(w.Service.WalletSession, sessions); sessions.Add(w.Service.WalletSession); }

        w.Service.Lock(); Changed();
        Assert.True(await w.Service.UnlockAsync()); Changed();
        Assert.True(await w.Service.UnlockAsync());                      // already unlocked: the same wallet, the same session
        Assert.Equal(sessions[^1], w.Service.WalletSession);
        await w.Service.RestoreWalletAsync(F.Mnemonic); Changed();       // restored over the one that was open
        await w.Service.ResetAsync(); Changed();
        await w.Service.CreateNewWalletAsync(); Changed();
        await w.Service.GetAllUtxosAsync();                              // reading changes nothing
        Assert.Equal(sessions[^1], w.Service.WalletSession);
    }
}

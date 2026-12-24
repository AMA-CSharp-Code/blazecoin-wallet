namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty reports 2026-12-23, the payment watcher on its own (what the real wallet service
/// hands it, end to end, is in ReadPathVerificationTests.Round23): a "Received" says only what
/// is proven, no coin is announced twice in a session, and a read that failed is not a poll.
/// </summary>
public class BountyRound23LiteTests
{
    private const long Blz = 100_000_000;
    private const long Fake500 = 500 * Blz;
    private const string Address = "BwatcherTestAddress";
    private const string Other = "BanotherTestAddress";
    private static readonly string T = new('1', 64);
    private static readonly string U = new('2', 64);

    /// <summary>A wallet view scripted read by read, for driving the real watcher on its own.</summary>
    private sealed class ScriptedSource : IWalletUtxoSource
    {
        public bool Unlocked = true;
        public bool IsUnlocked => Unlocked;
        /// <summary>Which unlocked wallet this is: a test changes it to lock, forget or swap the wallet.</summary>
        public int Session;
        public int WalletSession => Session;
        public bool ReadingForUser => false;
        public HashSet<string> Sent = [];
        public IReadOnlyCollection<string> SessionSentTxIds => Sent;
        /// <summary>The wallet's two addresses: a whole read reaches both, whether or not they hold a coin.</summary>
        private static readonly string[] Wallet = [Address, Other];
        public Func<LiteCoinRead> Next = () => new LiteCoinRead([], Complete: true) { ReadAddresses = Wallet };
        public Task<LiteCoinRead> ReadAllUtxosAsync(CancellationToken ct = default) => Task.FromResult(Next());

        public void Lists(params LiteOwnedUtxo[] rows) => Next = () => new LiteCoinRead(rows, Complete: true) { ReadAddresses = Wallet };
        /// <summary>A read that did not reach every address: only the addresses whose coins it lists were read.</summary>
        public void FailsWith(params LiteOwnedUtxo[] rows) => Next = () => new LiteCoinRead(rows, Complete: false);
    }

    private static LiteOwnedUtxo Row(string txId, int vout, long sats, int confs, bool verified, string address = Address) =>
        new(address, new Data.LiteChainUtxo(txId, vout, sats, confs, confs > 0 ? 100 : 0, false), verified);

    private static (IncomingPaymentWatcher Watcher, ScriptedSource Source, List<IncomingPayment> Events) WatcherOver(
        int maxRemembered = SeenOutpoints.DefaultCapacity)
    {
        var source = new ScriptedSource();
        var watcher = new IncomingPaymentWatcher(source) { MaxRemembered = maxRemembered };
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += events.Add;
        return (watcher, source, events);
    }

    // ════════════════════════ a "Received" says only what is proven ════════════════════════

    [Theory]
    [InlineData(true)]     // the genuine row listed first
    [InlineData(false)]    // the made-up row listed first
    public async Task An_unproven_unconfirmed_row_is_not_added_to_a_proven_coins_received(bool genuineFirst)
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();                                   // baseline: empty

        var genuine = Row(T, 0, 546, confs: 1, verified: true);          // genuine dust, proven
        var madeUp = Row(T, 1, Fake500, confs: 0, verified: false);      // nothing behind it
        source.Lists(genuineFirst ? [genuine, madeUp] : [madeUp, genuine]);
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);                                   // once
        Assert.Equal(T, p.TxId);
        Assert.Equal(546, p.AmountSatoshis);                             // was 50,000,000,546
        Assert.Equal(1, p.Confirmations);                                // was 0 with the made-up row first
        watcher.Dispose();
    }

    [Fact]
    public async Task The_confirmation_count_is_the_proven_coins_own_not_the_first_rows()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        // Three rows of one transaction; the first is the one that proves nothing.
        source.Lists(
            Row(T, 2, Fake500, confs: 0, verified: false),
            Row(T, 0, 30_000_000, confs: 7, verified: true),
            Row(T, 1, 20_000_000, confs: 6, verified: true));
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);
        Assert.Equal(50_000_000, p.AmountSatoshis);                      // the two proven coins
        // Theirs, and the lower of the two. What a proven row carries is no longer the gateway's
        // figure but the count the wallet can stand behind: the read path sets it
        // (BountyRound23ReviewTests.A_real_coin_listed_with_999_confirmations_is_announced_with_the_count_the_wallet_can_stand_behind).
        Assert.Equal(6, p.Confirmations);
        watcher.Dispose();
    }

    [Fact]
    public void An_unconfirmed_transaction_is_announced_with_no_confirmations_whatever_its_rows_say()
    {
        // A row below zero is not a count, and nothing here is proven.
        var sighting = Assert.Single(PaymentSightings.Read([Row(T, 0, Blz, confs: -7, verified: false), Row(T, 1, Blz, confs: 0, verified: false)], _ => false));

        Assert.Equal(new IncomingPayment(T, Address, 2 * Blz, 0), sighting.Payment);
    }

    [Fact]
    public async Task A_made_up_confirmed_row_alone_is_held_back_on_every_poll()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, Fake500, confs: 5, verified: false));
        for (var i = 0; i < 3; i++) await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_confirmed_unproven_sibling_holds_the_whole_transaction_back_until_it_verifies()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        // Two outputs to the wallet; the second is still in the queue.
        source.Lists(Row(T, 0, 30_000_000, confs: 2, verified: true), Row(T, 1, 20_000_000, confs: 2, verified: false));
        await watcher.PollOnceAsync();
        Assert.Empty(events);                                            // not half of it

        source.Lists(Row(T, 0, 30_000_000, confs: 3, verified: true), Row(T, 1, 20_000_000, confs: 3, verified: true));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);                                   // one announcement, with both
        Assert.Equal((50_000_000L, 3), (p.AmountSatoshis, p.Confirmations));
        watcher.Dispose();
    }

    [Fact]
    public async Task An_unconfirmed_row_alone_is_announced_as_unconfirmed()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, Fake500, confs: 0, verified: false));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);
        Assert.Equal((Fake500, 0), (p.AmountSatoshis, p.Confirmations)); // "Incoming … unconfirmed", never "Received"
        watcher.Dispose();
    }

    [Fact]
    public async Task A_payment_seen_unconfirmed_and_then_proven_is_announced_once()
    {
        // The honest sequence: in the mempool on one poll, mined and proven on a later one. It was
        // announced as incoming; the same coin confirming is not a second payment.
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, 2 * Blz, confs: 0, verified: false));
        await watcher.PollOnceAsync();
        source.Lists(Row(T, 0, 2 * Blz, confs: 1, verified: false));     // mined, proof still to come
        await watcher.PollOnceAsync();
        source.Lists(Row(T, 0, 2 * Blz, confs: 2, verified: true));
        await watcher.PollOnceAsync();

        Assert.Equal(0, Assert.Single(events).Confirmations);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_row_that_contradicted_the_proof_is_announced_when_it_is_itself_proven()
    {
        // What an honest gateway can serve as a block arrives: one output mined, its sibling
        // still listed as pending. The sibling is not lost, and not announced before it is proven.
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, 30_000_000, confs: 1, verified: true), Row(T, 1, 20_000_000, confs: 0, verified: false));
        await watcher.PollOnceAsync();
        Assert.Equal(30_000_000, Assert.Single(events).AmountSatoshis);

        source.Lists(Row(T, 0, 30_000_000, confs: 2, verified: true), Row(T, 1, 20_000_000, confs: 2, verified: true));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal((20_000_000L, 2), (events[1].AmountSatoshis, events[1].Confirmations));
        watcher.Dispose();
    }

    [Fact]
    public async Task A_row_that_goes_on_contradicting_the_proof_is_never_announced()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 120, verified: true));   // an old proven coin, baselined
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, 10 * Blz, confs: 120, verified: true), Row(T, 1, Fake500, confs: 0, verified: false));
        for (var i = 0; i < 4; i++) await watcher.PollOnceAsync();

        Assert.Empty(events);                                            // not even as "incoming": the transaction is mined
        watcher.Dispose();
    }

    [Fact]
    public async Task The_same_coin_listed_again_under_another_address_is_one_coin_and_the_proven_row_is_it()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        // The false claim on the coin is listed FIRST, at a made-up value.
        source.Lists(Row(T, 0, Fake500, confs: 0, verified: false, address: Other), Row(T, 0, 1 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);
        Assert.Equal((1 * Blz, 1, Address), (p.AmountSatoshis, p.Confirmations, p.Address));
        watcher.Dispose();
    }

    [Fact]
    public void Rows_of_one_transaction_read_one_way_whatever_their_order()
    {
        LiteOwnedUtxo[] rows =
        [
            Row(T, 0, 546, confs: 1, verified: true),
            Row(T, 1, Fake500, confs: 0, verified: false),
            Row(T, 2, 7 * Blz, confs: 0, verified: false, address: Other),
        ];

        foreach (var order in new[] { new[] { 0, 1, 2 }, [2, 1, 0], [1, 0, 2], [1, 2, 0] })
        {
            var sighting = Assert.Single(PaymentSightings.Read(order.Select(i => rows[i]), _ => false));
            Assert.Equal(new IncomingPayment(T, Address, 546, 1), sighting.Payment);
            Assert.Equal([$"{T}:0"], sighting.Outpoints);                // only what was announced is remembered
        }
    }

    [Fact]
    public void Rows_that_spell_one_txid_in_different_letter_case_are_one_transaction()
    {
        var sighting = Assert.Single(PaymentSightings.Read(
        [
            Row(T.Replace('1', 'a'), 1, Fake500, confs: 0, verified: false),
            Row(T.Replace('1', 'A'), 0, 546, confs: 1, verified: true),
        ], _ => false));

        Assert.Equal((546L, 1), (sighting.Payment.AmountSatoshis, sighting.Payment.Confirmations));   // not a second, "incoming" one of 500 BLZ
    }

    [Fact]
    public async Task A_claim_of_confirmations_that_is_not_proven_does_not_make_its_transaction_mined()
    {
        // Only a PROVEN coin says the transaction is in a block. A row that merely claims
        // confirmations — here one that was there at start-up and never verified — contradicts
        // nothing, so an unconfirmed sibling is announced as what it says it is: unconfirmed.
        var (watcher, source, events) = WatcherOver();
        var claim = Row(T, 0, 10 * Blz, confs: 5, verified: false);
        source.Lists(claim);
        await watcher.PollOnceAsync();                                   // baseline

        source.Lists(claim, Row(T, 1, 2 * Blz, confs: 0, verified: false));
        await watcher.PollOnceAsync();

        Assert.Equal((2 * Blz, 0), (Assert.Single(events).AmountSatoshis, events[0].Confirmations));
        watcher.Dispose();
    }

    [Fact]
    public void Of_two_rows_for_one_coin_a_claim_of_confirmations_is_not_taken_for_the_proven_one()
    {
        // The proven row has FEWER confirmations than the false claim on the same coin.
        var sighting = Assert.Single(PaymentSightings.Read(
        [
            Row(T, 0, Fake500, confs: 9, verified: false, address: Other),
            Row(T, 0, 1 * Blz, confs: 2, verified: true),
        ], _ => false));

        Assert.Equal(new IncomingPayment(T, Address, 1 * Blz, 2), sighting.Payment);
    }

    [Fact]
    public void A_coin_proven_spent_is_a_claim_and_holds_its_transaction_back()
    {
        var spent = new LiteOwnedUtxo(Address, new Data.LiteChainUtxo(T, 0, 10 * Blz, 9, 100, false), Verified: false, ProvenSpent: true);

        Assert.Empty(PaymentSightings.Read([spent, Row(T, 1, 1 * Blz, confs: 9, verified: true)], _ => false));
    }

    // ════════════════════════ no coin is announced twice in a session ════════════════════════

    [Fact]
    public async Task An_empty_poll_between_two_full_ones_announces_nothing_however_often()
    {
        var (watcher, source, events) = WatcherOver();
        var old = Row(T, 0, 250_000_000, confs: 120, verified: true);
        source.Lists(old);
        await watcher.PollOnceAsync();                                   // baseline: the old coin, silently

        for (var cycle = 0; cycle < 3; cycle++)
        {
            source.Lists();                                              // "200, no coins"
            await watcher.PollOnceAsync();
            source.Lists(old);
            await watcher.PollOnceAsync();
        }

        Assert.Empty(events);                                            // was "Received 2.5 BLZ · 120 conf", every cycle
        watcher.Dispose();
    }

    [Fact]
    public async Task One_addresss_coins_missing_for_a_poll_are_not_announced_when_they_are_back()
    {
        var (watcher, source, events) = WatcherOver();
        var a = Row(T, 0, 10 * Blz, confs: 120, verified: true);
        var b = Row(U, 0, 250_000_000, confs: 120, verified: true, address: Other);
        source.Lists(a, b);
        await watcher.PollOnceAsync();
        source.Lists(a);
        await watcher.PollOnceAsync();
        source.Lists(a, b);
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_payment_announced_once_is_not_announced_again_after_it_drops_out_and_returns()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        var paid = Row(T, 0, 3 * Blz, confs: 1, verified: true);
        source.Lists(paid);
        await watcher.PollOnceAsync();
        source.Lists();
        await watcher.PollOnceAsync();
        source.Lists(paid with { Utxo = paid.Utxo with { Confirmations = 3 } });
        await watcher.PollOnceAsync();
        // The same coin under the other letter case is still the same coin.
        source.Lists(Row(T.ToUpperInvariant(), 0, 3 * Blz, confs: 4, verified: true));
        await watcher.PollOnceAsync();

        Assert.Single(events);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_coin_spent_and_gone_does_not_stop_a_different_new_coin_announcing()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 50, verified: true));
        await watcher.PollOnceAsync();

        source.Lists();                                                  // spent: gone for good
        await watcher.PollOnceAsync();
        source.Lists(Row(U, 0, 4 * Blz, confs: 1, verified: true));      // a new payment arrives
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);
        Assert.Equal((U, 4 * Blz, 1), (p.TxId, p.AmountSatoshis, p.Confirmations));
        watcher.Dispose();
    }

    [Fact]
    public async Task A_second_output_of_a_transaction_seen_on_a_later_poll_is_its_own_announcement()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, 1 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        source.Lists(Row(T, 0, 1 * Blz, confs: 2, verified: true), Row(T, 1, 2 * Blz, confs: 2, verified: true));
        await watcher.PollOnceAsync();

        Assert.Equal([1 * Blz, 2 * Blz], events.Select(e => e.AmountSatoshis));   // never 3 BLZ: the first coin is not said twice
        watcher.Dispose();
    }

    [Fact]
    public async Task Stopping_the_watcher_ends_the_session_and_the_next_one_starts_from_a_silent_baseline()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 50, verified: true));
        await watcher.PollOnceAsync();

        watcher.Stop();                                                  // the app locked
        source.Lists(Row(T, 0, 10 * Blz, confs: 60, verified: true), Row(U, 0, 1 * Blz, confs: 5, verified: true));
        await watcher.PollOnceAsync();                                   // a new session's first poll
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    [Fact]
    public async Task Our_own_change_is_remembered_and_not_announced()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Sent.Add(T.ToUpperInvariant());                           // this session sent it
        source.Lists(Row(T, 1, 6 * Blz, confs: 0, verified: false));
        await watcher.PollOnceAsync();
        source.Sent.Clear();                                             // even if the wallet stops saying so
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    // ════════════════════════ a read that failed is not a poll ════════════════════════

    [Fact]
    public async Task A_failed_read_between_two_full_ones_announces_nothing()
    {
        var (watcher, source, events) = WatcherOver();
        var old = Row(T, 0, 250_000_000, confs: 120, verified: true);
        source.Lists(old);
        await watcher.PollOnceAsync();

        source.FailsWith();                                              // nothing could be read
        await watcher.PollOnceAsync();
        source.Lists(old);
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_session_whose_first_read_failed_does_not_announce_what_was_already_there()
    {
        // The start-up shape: the gateway answers 503 at launch. A failed read is never the
        // baseline — it was, and the first good poll then announced every coin in the wallet.
        var (watcher, source, events) = WatcherOver();
        LiteOwnedUtxo[] wallet =
        [
            Row(T, 0, 250_000_000, confs: 120, verified: true),
            Row(U, 0, 10 * Blz, confs: 4000, verified: true, address: Other),
        ];

        source.FailsWith();                                              // no address read at all
        await watcher.PollOnceAsync();
        source.FailsWith(wallet[0]);                                     // one address read, the other not
        await watcher.PollOnceAsync();
        source.Lists(wallet);                                            // the first whole read: the baseline
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();
        Assert.Empty(events);

        source.Lists([.. wallet, Row(new string('3', 64), 0, 1 * Blz, confs: 1, verified: true)]);
        await watcher.PollOnceAsync();
        Assert.Equal(1 * Blz, Assert.Single(events).AmountSatoshis);     // and the session is alive
        watcher.Dispose();
    }

    [Fact]
    public async Task Once_there_is_a_baseline_a_read_that_was_not_whole_announces_what_it_did_read_once()
    {
        // Review of 2026-12-23: every read that was not whole used to be skipped, and a wallet a
        // gateway seldom answers whole for (240 reads a minute) then announced nothing at all.
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();                                   // a whole read: the baseline

        var paid = Row(T, 0, 5 * Blz, confs: 1, verified: true);
        source.FailsWith(paid);                                          // seen in a read that was not whole
        await watcher.PollOnceAsync();
        Assert.Equal(5 * Blz, Assert.Single(events).AmountSatoshis);     // was: nothing until a whole read

        source.Lists(paid);
        await watcher.PollOnceAsync();
        source.FailsWith(paid);
        await watcher.PollOnceAsync();
        Assert.Single(events);                                           // and it stays announced once
        watcher.Dispose();
    }

    [Fact]
    public async Task A_read_that_throws_keeps_what_is_known()
    {
        var (watcher, source, events) = WatcherOver();
        var old = Row(T, 0, 250_000_000, confs: 120, verified: true);
        source.Lists(old);
        await watcher.PollOnceAsync();

        source.Next = () => throw new HttpRequestException("down");
        await watcher.PollOnceAsync();
        source.Lists(old);
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    // ════════════════════════ the memory is bounded ════════════════════════

    [Fact]
    public void The_memory_takes_in_what_fits_and_never_lets_go_of_anything()
    {
        var seen = new SeenOutpoints(capacity: 3);

        Assert.True(seen.TryAddAll(["a:0", "b:0"]));
        Assert.True(seen.TryAddAll(["A:0"]));                            // already there, whatever the case
        Assert.False(seen.TryAddAll(["c:0", "d:0"]));                    // room for one of the two
        Assert.False(seen.TryAddAll(["e:0"]));
        Assert.True(seen.TryAddAll(["b:0", "c:0"]));                     // nothing new to take in

        Assert.Equal(3, seen.Count);
        Assert.True(seen.Contains("a:0") && seen.Contains("B:0") && seen.Contains("c:0"));
        Assert.False(seen.Contains("d:0") || seen.Contains("e:0"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SeenOutpoints(0));
    }

    [Fact]
    public async Task A_flood_of_made_up_rows_fills_the_memory_and_then_announces_nothing_more()
    {
        var (watcher, source, events) = WatcherOver(maxRemembered: 5);
        var old = Row(T, 0, 10 * Blz, confs: 120, verified: true);
        source.Lists(old);
        await watcher.PollOnceAsync();

        // Every poll lists ten new made-up unconfirmed transactions.
        for (var poll = 0; poll < 3; poll++)
        {
            source.Lists(Enumerable.Range(0, 10).Select(i => Row($"{poll:x2}{i:x2}".PadRight(64, 'f'), 0, Blz, confs: 0, verified: false)).ToArray());
            await watcher.PollOnceAsync();
        }
        Assert.Equal(4, events.Count);                                   // the room that was left, then silence

        source.Lists(old);                                               // and the old coin is still known
        await watcher.PollOnceAsync();
        Assert.Equal(4, events.Count);
        watcher.Dispose();
    }

    [Fact]
    public async Task A_wallet_with_more_coins_than_the_memory_holds_stays_silent_about_them()
    {
        var (watcher, source, events) = WatcherOver(maxRemembered: 3);
        var wallet = Enumerable.Range(0, 8).Select(i => Row($"{i:x2}".PadRight(64, 'a'), 0, Blz, confs: 99, verified: true)).ToArray();
        source.Lists(wallet);

        for (var i = 0; i < 3; i++) await watcher.PollOnceAsync();

        Assert.Empty(events);                                            // the coins past the limit are not "new" on poll two
        watcher.Dispose();
    }

    // ════════════════════════ the just-spent marker ════════════════════════

    [Theory]
    //          listed  whole  age(s)  lapsed
    [InlineData(true, true, 5, false)]      // the gateway still lists it: keep hiding it
    [InlineData(false, true, 5, true)]      // a whole read without it: the gateway has caught up
    [InlineData(false, false, 5, false)]    // a failed read without it says nothing (was: lapsed)
    [InlineData(true, false, 5, false)]
    [InlineData(true, true, 121, true)]     // the backstop: two minutes, whatever is listed
    [InlineData(false, false, 121, true)]
    [InlineData(true, false, 120, false)]   // not before
    public void A_just_spent_coin_stops_being_hidden_only_on_a_whole_read_without_it_or_at_the_time_limit(
        bool listed, bool whole, int ageSeconds, bool lapsed)
    {
        Assert.Equal(TimeSpan.FromMinutes(2), LiteWalletService.PendingSpentTtl);
        Assert.Equal(lapsed, LiteWalletService.PendingSpentLapsed(listed, whole, TimeSpan.FromSeconds(ageSeconds)));
    }
}

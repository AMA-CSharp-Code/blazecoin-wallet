using System.Net;
using System.Text;
using BlazecoinWallet.Lite.Core.Tests;
using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// The review of 2026-12-23 of the round-twenty-three fixes, the parts that need no gateway on the
/// wire (those are in ReadPathVerificationTests.Round23Review): the confirmation count of a proven
/// coin, amounts no coin can have, the watcher's loop, its memory of one unlocked wallet, and what
/// a read that was not whole may and may not do.
/// </summary>
public class BountyRound23ReviewTests
{
    private const long Blz = 100_000_000;
    private const string Address = "BwatcherTestAddress";
    private const string Other = "BanotherTestAddress";
    private static readonly string T = new('1', 64);
    private static readonly string U = new('2', 64);
    private static readonly string V = new('3', 64);
    private static readonly ForkedChainFixture Fork = ForkedChainFixture.Pinned;

    // ════════════════════════ 1. the count a proven coin carries ════════════════════════

    private sealed class Headers(Func<long, string?> chain) : IHeaderReader
    {
        public Task<IReadOnlyList<string>> GetHeadersAsync(long fromHeight, int count, CancellationToken ct = default)
        {
            var served = new List<string>();
            for (var h = fromHeight; h < fromHeight + count && chain(h) is { } header; h++) served.Add(header);
            return Task.FromResult<IReadOnlyList<string>>(served);
        }
    }

    /// <summary>A gateway that can show the fixture's one real coin: X1's coinbase, at height 5.</summary>
    private sealed class CoinReader : IChainReader
    {
        private static bool Is(string txId) => string.Equals(txId, Fork.CoinTxId, StringComparison.OrdinalIgnoreCase);
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => true;
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) =>
            Task.FromResult<string?>(Is(txId) ? Fork.Coinbase.ToHex() : null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) =>
            Task.FromResult<string?>(Is(txId) ? Fork.CoinProofHex : null);
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) => Task.FromResult<LiteAddressSummary?>(null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteChainUtxo>>([]);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
    }

    /// <summary>The read path over a header chain verified to height 7 (S0 ← X1 ← X2 ← X3).</summary>
    private static async Task<ReadPathVerification> ReadPathAtSevenAsync()
    {
        var sync = new HeaderChainSync(new Headers(Fork.ChainX), new InMemoryWalletStateStore(), BlazecoinNetwork.Instance,
            Fork.CheckpointS0, Fork.Anchors(4)) { StateKeys = HeaderStateKeys.Keys };
        await sync.SyncAsync();
        Assert.Equal(7, sync.VerifiedTipHeight);
        return new ReadPathVerification(new LiteTxVerifier(new CoinReader(), BlazecoinNetwork.Instance, sync), new ChainCheckQueue(), null,
            new VerifiedCoinLedger(new InMemoryWalletStateStore()), sync);
    }

    private static LiteOwnedUtxo Listed(int confirmations, long height = 5) =>
        new(Fork.CoinAddress, new LiteChainUtxo(Fork.CoinTxId, 0, Fork.CoinSatoshis, confirmations, height, false));

    [Theory]
    [InlineData(999)]            // the reviewer's row
    [InlineData(int.MaxValue)]
    public async Task A_real_coin_listed_with_999_confirmations_is_announced_with_the_count_the_wallet_can_stand_behind(int claimed)
    {
        // The coin is in the block at height 5 and the wallet's own chain stands at 7: three confirmations.
        var readPath = await ReadPathAtSevenAsync();

        var proven = Assert.Single(await readPath.MarkCoinsAsync([Listed(claimed)], null, default));

        Assert.True(proven.Verified);
        Assert.Equal(3, proven.Utxo.Confirmations);                      // was the gateway's figure
        var announced = Assert.Single(PaymentSightings.Read([proven], _ => false)).Payment;
        Assert.Equal(new IncomingPayment(Fork.CoinTxId, Fork.CoinAddress, Fork.CoinSatoshis, 3), announced);   // was "… · 999 conf"
    }

    [Fact]
    public async Task The_count_is_never_raised_and_the_highest_of_several_rows_for_one_coin_is_cut_like_any_other()
    {
        var readPath = await ReadPathAtSevenAsync();

        // An honest gateway a block behind says 2: that stands.
        Assert.Equal(2, Assert.Single(await readPath.MarkCoinsAsync([Listed(2)], null, default)).Utxo.Confirmations);
        // One coin listed three times; the row with the most confirmations is the one kept, and it is cut.
        Assert.Equal(3, Assert.Single(await readPath.MarkCoinsAsync([Listed(1), Listed(999), Listed(2)], null, default)).Utxo.Confirmations);
        // The row's own height is not what is counted from: the proof says where the coin is.
        Assert.Equal(3, Assert.Single(await readPath.MarkCoinsAsync([Listed(999, height: 1)], null, default)).Utxo.Confirmations);
    }

    [Fact]
    public async Task A_coin_picked_for_a_spend_carries_the_same_count()
    {
        var readPath = await ReadPathAtSevenAsync();

        var pick = await readPath.ProveSpendableAsync([Listed(999) with { Verified = false }], null, 10, default);

        Assert.Empty(pick.Spendable);                                    // a coinbase three blocks deep: not mature
        Assert.Equal(Fork.CoinSatoshis, pick.ImmatureSatoshis);
        var marked = Assert.Single(await readPath.MarkCoinsAsync([Listed(999)], null, default));
        Assert.Equal(readPath.TrustedConfirmations(marked.Utxo), marked.Utxo.Confirmations);   // one figure, wherever it is read
    }

    [Fact]
    public async Task Where_the_wallet_counts_nothing_itself_the_sources_figure_stays()
    {
        // No header chain: the web head, which says so. The coin is proven; its depth is the gateway's word.
        var readPath = new ReadPathVerification(new LiteTxVerifier(new CoinReader(), BlazecoinNetwork.Instance), new ChainCheckQueue(), null,
            new VerifiedCoinLedger(new InMemoryWalletStateStore()), null);

        var proven = Assert.Single(await readPath.MarkCoinsAsync([Listed(999)], null, default));

        Assert.True(proven.Verified);
        Assert.Equal(999, proven.Utxo.Confirmations);
    }

    // ════════════════════════ 2. amounts, and the watcher's loop ════════════════════════

    [Fact]
    public void An_amount_is_between_nothing_and_all_the_money_there_is()
    {
        Assert.Equal(BlazecoinChain.MaxMoney, Satoshis.Most);
        Assert.True(Satoshis.IsAmount(0));
        Assert.True(Satoshis.IsAmount(Satoshis.Most));
        Assert.False(Satoshis.IsAmount(-1));
        Assert.False(Satoshis.IsAmount(Satoshis.Most + 1));
        Assert.False(Satoshis.IsAmount(long.MaxValue));
        Assert.False(Satoshis.IsAmount(long.MinValue));
    }

    [Fact]
    public void A_total_stops_at_all_the_money_there_is_and_never_wraps_or_throws()
    {
        Assert.Equal(5, Satoshis.Add(2, 3));
        Assert.Equal(-1, Satoshis.Add(2, -3));
        Assert.Equal(Satoshis.Most, Satoshis.Add(Satoshis.Most, 1));
        Assert.Equal(Satoshis.Most, Satoshis.Add(long.MaxValue, long.MaxValue));           // was an OverflowException, or −2
        Assert.Equal(-Satoshis.Most, Satoshis.Add(long.MinValue, long.MinValue));
        Assert.Equal(0, Satoshis.Sum([]));
        Assert.Equal(6, Satoshis.Sum([1, 2, 3]));
        Assert.Equal(Satoshis.Most, Satoshis.Sum(Enumerable.Repeat(Satoshis.Most, 60)));   // sixty honest-looking rows overflow 64 bits
        Assert.Equal(Satoshis.Most, Satoshis.Sum([long.MaxValue, long.MaxValue, -5]) + 5); // held at every step, not only at the end
        Assert.Equal(long.MaxValue, Satoshis.AddUncapped(long.MaxValue, 7));
        Assert.Equal(Satoshis.Most + 7, Satoshis.AddUncapped(Satoshis.Most, 7));           // a lifetime's receipts can pass the supply
    }

    /// <summary>A wallet view scripted read by read, for driving the real watcher on its own.</summary>
    private sealed class ScriptedSource : IWalletUtxoSource
    {
        public bool Unlocked = true;
        public bool IsUnlocked => Unlocked;
        public int Session;
        public int WalletSession => Session;
        public bool UserIsWaiting;
        public bool ReadingForUser => UserIsWaiting;
        public Func<IReadOnlyCollection<string>> SentNow = () => [];
        public IReadOnlyCollection<string> SessionSentTxIds => SentNow();
        /// <summary>The addresses the wallet has now; a test adds to it when one joins.</summary>
        public List<string> Addresses = [Address, Other];
        /// <summary>Addresses the wallet revealed for the user as new and saw empty.</summary>
        public List<string> Fresh = [];
        public Func<LiteCoinRead> Next;
        public int Reads;
        /// <summary>Called on every read, after it is counted: how a test waits for the loop's polls.</summary>
        public Action<int>? OnRead;
        public Task<LiteCoinRead> ReadAllUtxosAsync(CancellationToken ct = default)
        {
            var read = Next();
            Reads++;
            OnRead?.Invoke(Reads);
            return Task.FromResult(read);
        }

        public ScriptedSource() => Next = () => Read([], []);

        private LiteCoinRead Read(string[] unread, LiteOwnedUtxo[] rows) => new(rows, Complete: unread.Length == 0)
        {
            UnreadAddresses = unread,
            ReadAddresses = Addresses.Except(unread).ToList(),
            FreshAddresses = Fresh.ToList(),
        };

        /// <summary>A whole read: every address the wallet has was reached.</summary>
        public void Lists(params LiteOwnedUtxo[] rows) => Next = () => Read([], rows);
        /// <summary>A read that could not reach the named addresses, as the wallet service reports one.</summary>
        public void Misses(string[] unread, params LiteOwnedUtxo[] rows) => Next = () => Read(unread, rows);
    }

    private static LiteOwnedUtxo Row(string txId, int vout, long sats, int confs, bool verified, string address = Address) =>
        new(address, new LiteChainUtxo(txId, vout, sats, confs, confs > 0 ? 100 : 0, false), verified);

    private static (IncomingPaymentWatcher Watcher, ScriptedSource Source, List<IncomingPayment> Events) WatcherOver(TimeSpan? interval = null)
    {
        var source = new ScriptedSource();
        var watcher = new IncomingPaymentWatcher(source, interval);
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += p => { lock (events) events.Add(p); };
        return (watcher, source, events);
    }

    [Fact]
    public async Task Two_rows_whose_amounts_overflow_when_added_are_announced_at_the_most_there_is_and_end_nothing()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, long.MaxValue, confs: 0, verified: false), Row(T, 1, long.MaxValue, confs: 0, verified: false));
        await watcher.PollOnceAsync();                                   // was an OverflowException out of the cycle

        Assert.Equal((Satoshis.Most, 0), (Assert.Single(events).AmountSatoshis, events[0].Confirmations));
        source.Lists(Row(U, 0, 3 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        Assert.Equal(3 * Blz, events[1].AmountSatoshis);                 // and the watcher is still watching
        watcher.Dispose();
    }

    [Fact]
    public async Task A_cycle_that_fails_anywhere_costs_that_cycle_only()
    {
        // Not the read — that was always guarded — but what follows it.
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Lists(Row(T, 0, 3 * Blz, confs: 1, verified: true));
        source.SentNow = () => throw new InvalidOperationException("not foreseen");
        await watcher.PollOnceAsync();                                   // was: thrown to the caller, and out of the loop
        Assert.Empty(events);

        source.SentNow = () => [];
        await watcher.PollOnceAsync();
        Assert.Equal(3 * Blz, Assert.Single(events).AmountSatoshis);     // the next cycle announces it
        watcher.Dispose();
    }

    /// <summary>A clock whose one timer fires when the test says so: the poll loop's ticks, by hand.</summary>
    private sealed class HandTurned : TimeProvider
    {
        private TimerCallback? _tick;
        private object? _state;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            (_tick, _state) = (callback, state);
            return new Unused();
        }
        public void Tick() => _tick!(_state);
        private sealed class Unused : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task The_running_loop_outlives_cycles_that_fail()
    {
        // No timer of the machine's in it: each tick is given by hand, and the test goes on when the
        // loop has made the poll that tick asked for.
        var clock = new HandTurned();
        var source = new ScriptedSource();
        using var watcher = new IncomingPaymentWatcher(source, TimeSpan.FromSeconds(30)) { Time = clock };
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += events.Add;
        var polled = new SemaphoreSlim(0);
        async Task TickAsync()
        {
            clock.Tick();
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(30)), "the loop made no poll for a tick: it has ended");
        }

        watcher.Start();                                                 // the baseline (nothing listed), before Start returns
        Assert.Equal(1, source.Reads);
        source.OnRead = _ => polled.Release();
        source.Lists(Row(T, 0, 3 * Blz, confs: 1, verified: true));
        source.SentNow = () => throw new InvalidOperationException("not foreseen");
        for (var i = 0; i < 3; i++) await TickAsync();                   // three cycles fail, after their read
        Assert.Empty(events);

        source.SentNow = () => [];
        await TickAsync();
        await TickAsync();                                               // the cycle before this one has finished

        Assert.Equal(3 * Blz, Assert.Single(events).AmountSatoshis);     // was never: the first failure ended the loop for good
        Assert.Equal(6, source.Reads);
        Assert.True(watcher.IsRunning);
    }

    [Fact]
    public void A_watcher_whose_loop_has_ended_says_so_and_can_be_started_again()
    {
        // The one way left for the loop to end by itself: it cannot even make its timer.
        var source = new ScriptedSource();
        using var watcher = new IncomingPaymentWatcher(source, TimeSpan.Zero);

        watcher.Start();

        Assert.False(watcher.IsRunning);                                 // was true for the rest of the session with nothing polling, so Start() did nothing
        watcher.Start();
        Assert.False(watcher.IsRunning);
    }

    private sealed class OneAnswer(string pathEnd, HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith(pathEnd)
                ? new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static IndexerDataService Gateway(string pathEnd, string body) =>
        new(new HttpClient(new OneAnswer(pathEnd, HttpStatusCode.OK, body)) { BaseAddress = new Uri("https://gw.test/") },
            NullLogger<IndexerDataService>.Instance);

    private static string CoinRow(string amount = "500", string confirmations = "3", string outputIndex = "1", string blockHeight = "900") =>
        $$"""{"txId":"aa","outputIndex":{{outputIndex}},"amount":{{amount}},"confirmations":{{confirmations}},"blockHeight":{{blockHeight}},"isCoinbase":false}""";

    public static TheoryData<string, string> ImpossibleRows => new()
    {
        { "a negative amount", CoinRow(amount: "-1") },
        { "more than all the money there is", CoinRow(amount: "206500000000000001") },
        { "the largest number there is", CoinRow(amount: "9223372036854775807") },
        { "negative confirmations", CoinRow(confirmations: "-1") },
        { "a negative output index", CoinRow(outputIndex: "-1") },
        { "a negative height", CoinRow(blockHeight: "-5") },
    };

    [Theory]
    [MemberData(nameof(ImpossibleRows))]
    public async Task A_listing_with_a_row_no_coin_can_be_is_not_an_answer(string what, string row)
    {
        Assert.NotEmpty(what);
        // Alone, and between two rows nothing is wrong with: the whole answer goes.
        foreach (var body in new[] { $"[{row}]", $"[{CoinRow()},{row},{CoinRow(outputIndex: "2")}]" })
        {
            var lookup = await Gateway("/utxos", body).LookUpUtxosAsync("Bxyz");

            Assert.False(lookup.Answered);                               // was: the rows passed on as they came
            Assert.Empty(lookup.Coins);
        }
    }

    [Fact]
    public async Task The_edges_of_what_a_coin_can_be_are_still_coins()
    {
        var body = $"[{CoinRow(amount: "0", confirmations: "0", outputIndex: "0", blockHeight: "0")},{CoinRow(amount: "206500000000000000", confirmations: "2147483647")}]";

        var lookup = await Gateway("/utxos", body).LookUpUtxosAsync("Bxyz");

        Assert.True(lookup.Answered);
        Assert.Equal([0L, Satoshis.Most], lookup.Coins.Select(c => c.Amount));
    }

    [Theory]
    [InlineData("""{"balance":-1,"totalReceived":0,"totalSent":0,"txCount":1}""")]
    [InlineData("""{"balance":206500000000000001,"totalReceived":0,"totalSent":0,"txCount":1}""")]
    [InlineData("""{"balance":5,"totalReceived":-1,"totalSent":0,"txCount":1}""")]
    [InlineData("""{"balance":5,"totalReceived":0,"totalSent":-9223372036854775808,"txCount":1}""")]
    [InlineData("""{"balance":5,"totalReceived":0,"totalSent":0,"txCount":-1}""")]
    public async Task An_address_summary_with_a_figure_no_address_can_have_is_not_an_answer(string body)
    {
        var gateway = Gateway("/Bxyz", body);

        Assert.False((await gateway.LookUpAddressAsync("Bxyz")).Answered);
        Assert.Null(await gateway.GetAddressAsync("Bxyz"));
    }

    [Fact]
    public async Task A_summary_of_an_address_that_has_received_more_than_the_supply_over_time_is_an_answer()
    {
        var summary = await Gateway("/Bxyz", """{"balance":206500000000000000,"totalReceived":900000000000000000,"totalSent":693500000000000000,"txCount":70000}""")
            .GetAddressAsync("Bxyz");

        Assert.Equal((Satoshis.Most, 900_000_000_000_000_000L), (summary!.Balance, summary.TotalReceived));
    }

    [Theory]
    [InlineData("206500000000000001", "100")]     // receives more than there is
    [InlineData("-206500000000000001", "100")]    // or spends it
    [InlineData("-9223372036854775808", "100")]
    [InlineData("5", "-1")]                       // a negative height
    public async Task A_history_page_with_a_row_that_cannot_be_true_is_no_history(string amount, string height)
    {
        var good = """{"txId":"bb","blockHeight":7,"timestamp":"2026-10-01T00:00:00Z","amount":5,"type":"received"}""";
        var bad = $$"""{"txId":"aa","blockHeight":{{height}},"timestamp":"2026-10-01T00:00:00Z","amount":{{amount}},"type":"received"}""";

        Assert.Empty(await Gateway("/transactions", $$"""{"items":[{{good}},{{bad}}]}""").GetHistoryAsync("Bxyz"));
        Assert.Single(await Gateway("/transactions", $$"""{"items":[{{good}}]}""").GetHistoryAsync("Bxyz"));
        // All of it either way, to the satoshi, is still a row.
        var edge = $$"""{"txId":"cc","blockHeight":0,"timestamp":"2026-10-01T00:00:00Z","amount":-206500000000000000,"type":"sent"}""";
        Assert.Single(await Gateway("/transactions", $$"""{"items":[{{edge}}]}""").GetHistoryAsync("Bxyz"));
    }

    private sealed class EveryAddressHolds(long satoshis, int used) : IChainReader, IAddressLookup
    {
        private int _asked;
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => true;
        public Task<AddressLookup> LookUpAddressAsync(string address, CancellationToken ct = default) =>
            Task.FromResult(_asked++ < used ? new AddressLookup(true, new LiteAddressSummary(satoshis, satoshis, 0, 1)) : new AddressLookup(true, null));
        public async Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default) => (await LookUpAddressAsync(a, ct)).Summary;
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteChainUtxo>>([]);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string t, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string t, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task A_watched_accounts_total_and_a_wallets_summary_stop_at_the_most_there_is_too()
    {
        // Sixty addresses, each said to hold all the money there is.
        var source = new EveryAddressHolds(Satoshis.Most, used: 60);
        var account = new WatchEntry("Account", LiteHdWallet.Restore(MinedBlockFixture.Mnemonic).GetAccountXpub(), "xpub");

        var watched = await new WatchBalances(source, source).ReadAsync(account);

        Assert.Equal(Satoshis.Most, watched.Satoshis);                   // was a figure wrapped round 64 bits

        var state = new InMemoryWalletStateStore();
        await state.SetRevealedAddressCountAsync(60);
        var vault = new OneWallet();
        var svc = new LiteWalletService(vault, new EveryAddressHolds(Satoshis.Most, used: 60), new NoRelay(), stateStore: state);
        Assert.True(await svc.UnlockAsync());
        var summary = await svc.GetSummaryAsync();
        Assert.Equal((Satoshis.Most, 60), (summary!.Balance, summary.TxCount));
    }

    private sealed class OneWallet : ISeedVault
    {
        public Task<bool> HasWalletAsync() => Task.FromResult(true);
        public Task SaveMnemonicAsync(string m) => Task.CompletedTask;
        public Task<string?> LoadMnemonicAsync() => Task.FromResult<string?>(MinedBlockFixture.Mnemonic);
        public Task ClearAsync() => Task.CompletedTask;
    }

    private sealed class NoRelay : ITxRelay
    {
        public Task<LiteBroadcastResult> BroadcastAsync(string rawTxHex, CancellationToken ct = default) =>
            Task.FromResult(LiteBroadcastResult.Fail("not in this test", BroadcastFailureKind.Unreachable));
    }

    // ════════════════════════ 5. the baseline, address by address ════════════════════════

    private const string Third = "BthirdTestAddress";

    [Fact]
    public async Task A_first_read_that_missed_an_address_is_a_baseline_for_the_addresses_it_reached()
    {
        var (watcher, source, events) = WatcherOver();
        var onA = Row(T, 0, 10 * Blz, confs: 120, verified: true);
        var onB = Row(U, 0, 250_000_000, confs: 4000, verified: true, address: Other);

        source.Misses([Other], onA);                                     // the session's first read: B could not be read
        await watcher.PollOnceAsync();
        source.Misses([Other], onA, Row(V, 0, 1 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        Assert.Equal(V, Assert.Single(events).TxId);                     // a payment to A is announced: was nothing, for as long as B failed

        source.Lists(onA, onB, Row(V, 0, 1 * Blz, confs: 2, verified: true));
        await watcher.PollOnceAsync();                                   // B is read for the first time
        await watcher.PollOnceAsync();
        Assert.Single(events);                                           // its old coin is recorded, not announced

        var fresh = Row(new string('4', 64), 0, 2 * Blz, confs: 1, verified: true, address: Other);
        source.Lists(onA, onB, fresh);
        await watcher.PollOnceAsync();
        Assert.Equal((2 * Blz, Other), (events[1].AmountSatoshis, events[1].Address));   // and from then on B announces like any address
        watcher.Dispose();
    }

    [Fact]
    public async Task An_address_first_reached_by_a_later_partial_read_is_recorded_then_and_only_then()
    {
        var (watcher, source, events) = WatcherOver();
        source.Addresses.Add(Third);
        var onB = Row(U, 0, 250_000_000, confs: 4000, verified: true, address: Other);
        var onC = Row(V, 0, 7 * Blz, confs: 9000, verified: true, address: Third);

        source.Misses([Other, Third]);                                   // only A was read
        await watcher.PollOnceAsync();
        source.Misses([Third], onB);                                     // B reached, C still not
        await watcher.PollOnceAsync();
        source.Misses([Other], onC);                                     // C reached, B missed this time
        await watcher.PollOnceAsync();
        source.Lists(onB, onC);
        await watcher.PollOnceAsync();

        Assert.Empty(events);                                            // neither old coin was ever "received"
        watcher.Dispose();
    }

    [Fact]
    public async Task A_coin_missing_from_a_partial_read_is_not_forgotten_and_one_seen_only_in_the_unread_part_waits_for_it()
    {
        var (watcher, source, events) = WatcherOver();
        var onA = Row(T, 0, 10 * Blz, confs: 120, verified: true);
        var onB = Row(U, 0, 250_000_000, confs: 4000, verified: true, address: Other);
        source.Lists(onA, onB);
        await watcher.PollOnceAsync();                                   // a whole baseline

        var paidToB = Row(V, 0, 1 * Blz, confs: 1, verified: true, address: Other);
        for (var i = 0; i < 3; i++)
        {
            source.Misses([Other], onA);                                 // B unreadable while the payment arrives
            await watcher.PollOnceAsync();
        }
        Assert.Empty(events);

        source.Lists(onA, onB, paidToB);
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();
        Assert.Equal(V, Assert.Single(events).TxId);                     // announced when B is next read; onB is not announced again
        watcher.Dispose();
    }

    [Fact]
    public async Task An_address_that_joins_the_wallet_after_the_baseline_brings_its_old_coins_in_silently()
    {
        // Second review of 2026-12-23. A restore's discovery, an unlock's load, the look-ahead: each
        // adds addresses to a wallet the watcher is already polling, and what they hold is old.
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 120, verified: true));
        await watcher.PollOnceAsync();                                   // a whole read of the wallet as it is then: two addresses

        source.Addresses.Add(Third);
        var old = Row(U, 0, 7 * Blz, confs: 5000, verified: true, address: Third);
        source.Lists(Row(T, 0, 10 * Blz, confs: 121, verified: true), old);
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();
        Assert.Empty(events);                                            // was "Received 7 BLZ · 5000 conf"

        source.Lists(Row(T, 0, 10 * Blz, confs: 122, verified: true), old, Row(V, 0, 1 * Blz, confs: 1, verified: true, address: Third));
        await watcher.PollOnceAsync();
        Assert.Equal(V, Assert.Single(events).TxId);                     // once its baseline is taken it announces like any address
        watcher.Dispose();
    }

    [Fact]
    public async Task An_address_that_joined_empty_announces_the_first_payment_to_it()
    {
        // Its baseline is taken by the read that reaches it and finds nothing: the wallet says which
        // addresses a read reached, not only the ones that hold a coin.
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();

        source.Addresses.Add(Third);                                     // joins, with possible history, and holds nothing
        await watcher.PollOnceAsync();
        source.Lists(Row(V, 0, 1 * Blz, confs: 1, verified: true, address: Third));
        await watcher.PollOnceAsync();

        Assert.Equal((V, Third), (Assert.Single(events).TxId, events[0].Address));
        watcher.Dispose();
    }

    [Fact]
    public async Task A_payment_to_an_address_just_revealed_as_new_is_announced_by_the_first_read_of_it()
    {
        // The user asks for a new address, shows it, and is paid before the next poll.
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 120, verified: true));
        await watcher.PollOnceAsync();

        source.Addresses.Add(Third);
        source.Fresh.Add(Third);                                         // the wallet revealed it, and saw it empty
        source.Lists(Row(T, 0, 10 * Blz, confs: 121, verified: true), Row(V, 0, 1 * Blz, confs: 0, verified: false, address: Third));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        var p = Assert.Single(events);                                   // once
        Assert.Equal((V, Third, 1 * Blz, 0), (p.TxId, p.Address, p.AmountSatoshis, p.Confirmations));
        watcher.Dispose();
    }

    [Fact]
    public async Task An_address_called_fresh_before_the_watcher_began_is_not_new_to_it()
    {
        // The watcher starts (or starts again) after the reveal: what the address holds by then may
        // have been announced already, or simply have been there. The first read of it is silent.
        var (watcher, source, events) = WatcherOver();
        source.Addresses.Add(Third);
        source.Fresh.Add(Third);
        source.Misses([Third]);                                          // the first read does not even reach it
        await watcher.PollOnceAsync();

        source.Lists(Row(V, 0, 1 * Blz, confs: 3, verified: true, address: Third));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        Assert.Empty(events);
        watcher.Dispose();
    }

    [Fact]
    public void A_coin_listed_on_an_address_the_read_does_not_name_still_counts_as_that_address_reached()
    {
        var session = new WatchSession(walletSession: 0);
        var old = Row(T, 0, 10 * Blz, confs: 120, verified: true);
        Assert.Empty(session.Take(new LiteCoinRead([], Complete: true), []));              // a baseline of no address at all

        Assert.Empty(session.Take(new LiteCoinRead([old], Complete: true), []));           // the address is first reached here: silent
        var paid = Row(U, 0, 1 * Blz, confs: 1, verified: true);
        Assert.Equal(U, Assert.Single(session.Take(new LiteCoinRead([old, paid], Complete: true), [])).TxId);
    }

    [Fact]
    public async Task While_the_wallet_reads_for_the_user_the_watcher_does_not_read_at_all()
    {
        var (watcher, source, events) = WatcherOver();
        await watcher.PollOnceAsync();
        Assert.Equal(1, source.Reads);

        source.UserIsWaiting = true;                                     // "send everything" is going back for missed addresses
        source.Lists(Row(T, 0, 3 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();
        Assert.Equal(1, source.Reads);                                   // was one read of every address per poll, against the same allowance
        Assert.Empty(events);

        source.UserIsWaiting = false;
        await watcher.PollOnceAsync();
        Assert.Equal(3 * Blz, Assert.Single(events).AmountSatoshis);     // nothing is lost by the wait
        watcher.Dispose();
    }

    // ════════════════════════ going back for addresses that could not be read ════════════════════════

    /// <summary>A source scripted answer by answer, and the waits asked of the clock.</summary>
    private sealed class Paced
    {
        public readonly PacedReread Reread = new();
        public readonly List<TimeSpan> Waits = [];
        public readonly List<string> Asked = [];
        public Func<string, int, UtxoLookup> Answer = (_, _) => new UtxoLookup(true, []);

        public Paced() => Reread.Pause = (wait, _) => { Waits.Add(wait); return Task.CompletedTask; };

        public Task RunAsync(Dictionary<string, UtxoLookup> listings, CancellationToken ct = default) =>
            Reread.RunAsync(listings, (address, _) =>
            {
                Asked.Add(address);
                return Task.FromResult(Answer(address, Asked.Count));
            }, ct);
    }

    private static readonly UtxoLookup Refused = new(false, []) { SlowDown = true };
    private static UtxoLookup RefusedFor(int seconds) => new(false, []) { SlowDown = true, RetryAfter = TimeSpan.FromSeconds(seconds) };
    private static readonly UtxoLookup Held = new(true, [new LiteChainUtxo(new string('9', 64), 0, Blz, 3, 100, false)]);

    [Fact]
    public async Task A_whole_read_is_not_gone_back_over()
    {
        var paced = new Paced();
        await paced.RunAsync(new() { ["a"] = Held, ["b"] = new UtxoLookup(true, []) });

        Assert.Empty(paced.Asked);
        Assert.Empty(paced.Waits);
    }

    [Fact]
    public async Task Only_the_addresses_that_were_missed_are_asked_again_after_the_wait_the_source_named()
    {
        var paced = new Paced();
        var listings = new Dictionary<string, UtxoLookup> { ["a"] = Held, ["b"] = RefusedFor(41), ["c"] = RefusedFor(40), ["d"] = new(true, []) };

        await paced.RunAsync(listings);

        Assert.Equal(["b", "c"], paced.Asked);                           // not the two that were read
        Assert.Equal([TimeSpan.FromSeconds(42)], paced.Waits);           // the longest asked for, and a second over
        Assert.All(listings.Values, l => Assert.True(l.Answered));
    }

    [Fact]
    public async Task With_no_wait_named_it_waits_by_its_own_steps_and_stops_asking_when_told_to_slow_down_again()
    {
        var paced = new Paced();
        // Refused until the fourth round; each round's first ask is the only one made.
        paced.Answer = (_, n) => n <= 3 ? Refused : new UtxoLookup(true, []);
        var listings = new Dictionary<string, UtxoLookup> { ["a"] = Refused, ["b"] = Refused, ["c"] = Refused };

        await paced.RunAsync(listings);

        Assert.Equal(PacedReread.Steps, paced.Waits);                    // 3, 7, 20, 32 s: past a one-minute window
        Assert.Equal(TimeSpan.FromSeconds(62), paced.Waits.Aggregate(TimeSpan.Zero, (sum, w) => sum + w));
        Assert.Equal(["a", "a", "a", "a", "b", "c"], paced.Asked);       // one ask a refused round, not three
        Assert.All(listings.Values, l => Assert.True(l.Answered));
    }

    [Fact]
    public async Task It_gives_up_after_its_rounds_and_says_what_is_still_unread()
    {
        var paced = new Paced { Answer = (_, _) => Refused };
        var listings = new Dictionary<string, UtxoLookup> { ["a"] = Refused, ["b"] = Held };

        await paced.RunAsync(listings);

        Assert.Equal(4, paced.Waits.Count);
        Assert.Equal(4, paced.Asked.Count);
        Assert.False(listings["a"].Answered);
        Assert.True(listings["a"].SlowDown);                             // the caller can say why
        Assert.Same(Held, listings["b"]);
    }

    [Fact]
    public async Task It_never_waits_longer_in_all_than_its_patience_whatever_the_source_asks()
    {
        var paced = new Paced { Answer = (_, _) => RefusedFor(50) };
        await paced.RunAsync(new() { ["a"] = RefusedFor(50) });
        Assert.Equal([TimeSpan.FromSeconds(51)], paced.Waits);           // a second wait of 51 s would pass 75 s

        var absurd = new Paced();
        var listings = new Dictionary<string, UtxoLookup> { ["a"] = RefusedFor(86_400) };
        await absurd.RunAsync(listings);
        Assert.Empty(absurd.Waits);                                      // "come back tomorrow" is not waited for at all
        Assert.Empty(absurd.Asked);
        Assert.False(listings["a"].Answered);
    }

    [Fact]
    public async Task An_address_that_failed_for_another_reason_is_asked_once_more_at_once_and_no_more()
    {
        var paced = new Paced { Answer = (address, _) => address == "a" ? UtxoLookup.NotAnswered : Held };
        var listings = new Dictionary<string, UtxoLookup> { ["a"] = UtxoLookup.NotAnswered, ["b"] = UtxoLookup.NotAnswered, ["c"] = Held };

        await paced.RunAsync(listings);

        Assert.Empty(paced.Waits);                                       // nothing says waiting would help
        Assert.Equal(["a", "b"], paced.Asked);                           // once each
        Assert.False(listings["a"].Answered);
        Assert.Same(Held, listings["b"]);                                // the dropped connection answered the second time
    }

    [Fact]
    public async Task The_callers_cancellation_ends_it_in_the_wait_or_between_two_asks()
    {
        using var caller = new CancellationTokenSource();
        var inTheWait = new Paced();
        inTheWait.Reread.Pause = (_, ct) => { caller.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inTheWait.RunAsync(new() { ["a"] = Refused }, caller.Token));
        Assert.Empty(inTheWait.Asked);

        using var second = new CancellationTokenSource();
        var betweenAsks = new Paced();
        betweenAsks.Answer = (_, _) => { second.Cancel(); return UtxoLookup.NotAnswered; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            betweenAsks.RunAsync(new() { ["a"] = UtxoLookup.NotAnswered, ["b"] = UtxoLookup.NotAnswered }, second.Token));
        Assert.Equal(["a"], betweenAsks.Asked);
    }

    // ════════════════════════ 6. what was seen belongs to one unlocked wallet ════════════════════════

    [Fact]
    public async Task Another_wallet_in_the_same_session_starts_from_its_own_silent_baseline()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 50, verified: true));
        await watcher.PollOnceAsync();                                   // the first wallet's baseline

        // "Forget wallet", then another is restored. Nobody stopped the watcher.
        source.Session++;
        source.Lists(Row(U, 0, 7 * Blz, confs: 900, verified: true), Row(V, 0, 1 * Blz, confs: 30, verified: true));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();
        Assert.Empty(events);                                            // was two "Received": the restored wallet's own old coins

        // And the first wallet's memory does not hide the second's payments: the same coin, new to this wallet.
        source.Lists(Row(U, 0, 7 * Blz, confs: 901, verified: true), Row(V, 0, 1 * Blz, confs: 31, verified: true),
            Row(T, 0, 10 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        Assert.Equal(T, Assert.Single(events).TxId);                     // was nothing: "already seen", by another wallet
        watcher.Dispose();
    }

    [Fact]
    public async Task A_poll_that_finds_the_wallet_locked_forgets_what_it_had_seen()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 50, verified: true));
        await watcher.PollOnceAsync();

        source.Unlocked = false;
        await watcher.PollOnceAsync();
        Assert.Equal(1, source.Reads);                                   // a locked wallet is not read

        // Unlocked again — here, to show the lock alone is enough, under the same number.
        source.Unlocked = true;
        source.Lists(Row(T, 0, 10 * Blz, confs: 60, verified: true), Row(U, 0, 1 * Blz, confs: 5, verified: true));
        await watcher.PollOnceAsync();
        await watcher.PollOnceAsync();

        Assert.Empty(events);                                            // a fresh baseline, not "one new coin"
        watcher.Dispose();
    }

    [Fact]
    public async Task Rows_read_from_a_wallet_that_changed_during_the_read_are_nobodys()
    {
        var (watcher, source, events) = WatcherOver();
        source.Lists(Row(T, 0, 10 * Blz, confs: 50, verified: true));
        await watcher.PollOnceAsync();

        // The read starts on one wallet and ends after it was forgotten and another restored.
        source.Next = () =>
        {
            source.Session++;
            return new LiteCoinRead([Row(T, 0, 10 * Blz, confs: 50, verified: true), Row(U, 0, 5 * Blz, confs: 1, verified: true)], Complete: true);
        };
        await watcher.PollOnceAsync();
        Assert.Empty(events);                                            // not announced to the new wallet

        // Nor are they its baseline: the new wallet's first own read is.
        source.Lists(Row(V, 0, 2 * Blz, confs: 700, verified: true));
        await watcher.PollOnceAsync();
        source.Lists(Row(V, 0, 2 * Blz, confs: 701, verified: true), Row(U, 0, 5 * Blz, confs: 1, verified: true));
        await watcher.PollOnceAsync();
        Assert.Equal(U, Assert.Single(events).TxId);                     // new to THIS wallet, so announced
        watcher.Dispose();
    }

    // ════════════════════════ 8. one of each ════════════════════════

    [Fact]
    public void An_output_has_one_key_wherever_outputs_are_looked_up()
    {
        var row = Row(T, 7, Blz, confs: 1, verified: true);

        Assert.Equal($"{T}:7", LiteOutpoint.Key(T, 7));
        Assert.Equal(LiteOutpoint.Key(T, 7), PaymentSightings.OutpointKey(row));
        Assert.Equal(LiteOutpoint.Key(T, 7), SpentCoinGuard.Key(T, 7));
    }

    [Fact]
    public void The_sighting_and_the_read_path_drop_the_same_rows_of_a_mined_transaction()
    {
        // One rule, called from both: whatever it keeps of these rows is all the sighting speaks of.
        LiteOwnedUtxo[] rows =
        [
            Row(T, 0, 546, confs: 1, verified: true),
            Row(T, 1, 500 * Blz, confs: 0, verified: false),
            Row(U, 0, 2 * Blz, confs: 0, verified: false),
        ];
        var mined = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { T };

        var kept = ReadPathVerification.WithoutPendingRowsOfMinedTransactions(rows, mined);
        var spoken = PaymentSightings.Read(rows, _ => false).SelectMany(s => s.Outpoints).ToList();

        Assert.Equal(kept.Select(PaymentSightings.OutpointKey), spoken);
    }
}

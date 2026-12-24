using System.Net;
using System.Text;
using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using F = BlazecoinWallet.Lite.Tests.MinedBlockFixture;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty reports 2026-12-23, end to end over the production read path (the watcher on its
/// own is in BountyRound23LiteTests):
/// <list type="bullet">
/// <item>a gateway put a made-up unconfirmed row under the txid of a genuine proven coin, and the
/// toast read "Received 500.00000546 BLZ · 1 conf";</item>
/// <item>one failed or empty answer to a coin read made the next good one announce every old
/// coin again as received, and showed as a balance of 0 meanwhile;</item>
/// <item>the same failed read let the coins this session had just spent count again.</item>
/// </list>
/// </summary>
public partial class ReadPathVerificationTests
{
    private const long Blz = 100_000_000;
    private const long Fake500 = 500 * Blz;

    private static (IncomingPaymentWatcher Watcher, List<IncomingPayment> Events) Watch(LiteWalletService service)
    {
        var watcher = new IncomingPaymentWatcher(service);
        var events = new List<IncomingPayment>();
        watcher.PaymentReceived += events.Add;
        return (watcher, events);
    }

    // ════════════════════════ a made-up row beside a proven coin ════════════════════════

    /// <summary>The genuine coin is transaction 9 of the mined fixture block (1 BLZ to receive[0]);
    /// the made-up row claims output 1 of the same transaction, which has ONE output.</summary>
    [Theory]
    [InlineData(true)]     // genuine row listed first
    [InlineData(false)]    // made-up row listed first
    public async Task A_made_up_unconfirmed_row_under_a_proven_coins_txid_is_not_a_coin(bool genuineFirst)
    {
        var w = await OpenAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);                                        // baseline: an empty wallet

        if (genuineFirst) w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        w.Gateway.Coin(F.Receive0, F.TxId(9), 1, Fake500, confs: 0);
        if (!genuineFirst) w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        await PollAsync(watcher);
        await PollAsync(watcher);

        // What the wallet makes of the rows: the made-up one is gone.
        var coin = Assert.Single(await w.Service.GetAllUtxosAsync());    // was two rows
        Assert.Equal((0, true, 1 * Blz), (coin.Utxo.OutputIndex, coin.Verified, coin.Utxo.Amount));

        // What was announced: the proven coin, as itself.
        var p = Assert.Single(events);
        Assert.Equal(F.TxId(9), p.TxId);
        Assert.Equal(1 * Blz, p.AmountSatoshis);                         // was 501 BLZ
        Assert.Equal(1, p.Confirmations);                                // was 0 with the made-up row first

        // The balance card and the spend path.
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((1 * Blz, 0L, 0L), (card.Spendable, card.Unverified, card.UnconfirmedIncoming));   // was "500 BLZ incoming"
        Assert.False(card.Incomplete);
        var send = await w.Service.SendAsync(F.Receive1, 2 * Blz);
        Assert.False(send.Success);
        Assert.Contains("Insufficient spendable balance: 1 BLZ available", send.Error);
        Assert.Null(w.Gateway.BroadcastHex);
    }

    /// <summary>The made-up row names a REAL second output of the proven transaction (fixture tx 12
    /// pays 0.3 + 0.2 BLZ) at a wrong value and zero confirmations.</summary>
    [Fact]
    public async Task A_real_output_listed_as_unconfirmed_at_a_made_up_value_waits_until_it_is_listed_as_mined()
    {
        var w = await OpenAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coin(F.Receive0, F.TxId(12), 0, 30_000_000, confs: 2);
        w.Gateway.Coin(F.Receive0, F.TxId(12), 1, Fake500, confs: 0);    // really 0.2 BLZ, and mined
        await PollAsync(watcher);

        var first = Assert.Single(events);
        Assert.Equal((30_000_000L, 2), (first.AmountSatoshis, first.Confirmations));   // was 500.3 BLZ
        Assert.Equal(30_000_000, await w.Service.GetSpendableAsync());
        Assert.Equal(0, (await w.Service.GetBalanceBreakdownAsync()).UnconfirmedIncoming);

        // Listed as what it is — mined — it is proven like any coin, at what the chain says.
        w.Gateway.Coins[F.Receive0] = [];
        w.Gateway.Coin(F.Receive0, F.TxId(12), 0, 30_000_000, confs: 3);
        w.Gateway.Coin(F.Receive0, F.TxId(12), 1, Fake500, confs: 3);
        await PollAsync(watcher);
        await PollAsync(watcher);

        Assert.Equal(2, events.Count);
        Assert.Equal((20_000_000L, 3), (events[1].AmountSatoshis, events[1].Confirmations));
        Assert.Equal(50_000_000, await w.Service.GetSpendableAsync());
    }

    /// <summary>The same OUTPOINT listed twice: once truthfully, once under another of the wallet's
    /// addresses at zero confirmations and a made-up value.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_same_outpoint_under_a_second_address_as_unconfirmed_is_not_a_coin(bool genuineFirst)
    {
        // The read goes receive[0] then receive[1]; which address holds the truth decides the order.
        var (real, other) = genuineFirst ? (F.Receive0, F.Receive1) : (F.Receive1, F.Receive0);
        var txId = genuineFirst ? F.TxId(9) : F.TxId(10);
        var sats = genuineFirst ? 1 * Blz : 250_000_000;
        var w = await OpenAsync(gw => gw.Used(F.Receive1));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coin(real, txId, 0, sats, confs: 1);
        w.Gateway.Coin(other, txId, 0, Fake500, confs: 0);
        await PollAsync(watcher);

        var p = Assert.Single(events);
        Assert.Equal((sats, 1, real), (p.AmountSatoshis, p.Confirmations, p.Address));   // was 500 BLZ more
        Assert.Equal(real, Assert.Single(await w.Service.GetAllUtxosAsync()).Address);
    }

    [Fact]
    public async Task Until_the_coin_is_proven_nothing_is_announced_and_then_only_the_coin()
    {
        var w = await OpenAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        w.Gateway.Coin(F.Receive0, F.TxId(9), 1, Fake500, confs: 0);
        w.Gateway.Withheld.Add(F.TxId(9));                               // the proof is not served yet
        await PollAsync(watcher);

        // Nothing is proven, so nothing contradicts anything: two claims, neither of them money.
        Assert.Empty(events);                                            // the transaction waits as a whole
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((0L, 1 * Blz, Fake500), (card.Spendable, card.Unverified, card.UnconfirmedIncoming));

        w.Gateway.Withheld.Clear();
        w.Now += TimeSpan.FromSeconds(11);
        await PollAsync(watcher);

        Assert.Equal((1 * Blz, 1), (Assert.Single(events).AmountSatoshis, events[0].Confirmations));
        Assert.Equal(0, (await w.Service.GetBalanceBreakdownAsync()).UnconfirmedIncoming);
    }

    [Fact]
    public async Task A_made_up_CONFIRMED_sibling_still_holds_the_whole_transaction_back()
    {
        var w = await OpenAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        w.Gateway.Coin(F.Receive0, F.TxId(9), 1, Fake500, confs: 5);
        for (var i = 0; i < 3; i++)
        {
            await PollAsync(watcher);
            w.Now += TimeSpan.FromMinutes(11);
        }

        Assert.Empty(events);
        Assert.Equal(Fake500, (await w.Service.GetBalanceBreakdownAsync()).Unverified);   // shown as a claim
    }

    [Fact]
    public async Task An_unconfirmed_row_of_ANOTHER_transaction_is_still_incoming_beside_a_proven_coin()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 120));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coin(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 0);     // a payment on its way
        await PollAsync(watcher);

        Assert.Equal(2, (await w.Service.GetAllUtxosAsync()).Count);
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((TenBlz, 1 * Blz), (card.Spendable, card.UnconfirmedIncoming));
        Assert.Equal((F.TxId(9), 0), (Assert.Single(events).TxId, events[0].Confirmations));
    }

    [Fact]
    public void Only_unconfirmed_rows_of_a_transaction_proven_mined_are_left_out()
    {
        LiteOwnedUtxo Listed(string txId, int vout, int confs) =>
            new(F.Receive0, new LiteChainUtxo(txId, vout, 1, confs, confs > 0 ? F.BlockHeight : 0, false), Verified: false);
        var mined = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { F.TxId(9).ToUpperInvariant() };

        var kept = ReadPathVerification.WithoutPendingRowsOfMinedTransactions(
        [
            Listed(F.TxId(9), 0, confs: 1),     // the proven coin itself
            Listed(F.TxId(9), 1, confs: 0),     // contradicts the proof
            Listed(F.TxId(9), 2, confs: 3),     // a confirmed claim: checked like any other, not dropped here
            Listed(F.TxId(10), 0, confs: 0),    // another transaction: plainly incoming
        ], mined);

        Assert.Equal([(F.TxId(9), 0), (F.TxId(9), 2), (F.TxId(10), 0)], kept.Select(u => (u.Utxo.TxId, u.Utxo.OutputIndex)));
    }

    // ════════════════════════ a read that failed — the production HTTP chain ════════════════════════

    public enum Fault { None, Http500, Http502, Http503, Http429, EmptyOk, NotJson, CutOffJson, TimedOut, Unreachable }

    /// <summary>Two gateways on the wire (a.test preferred, b.test the failover). Each answers a
    /// <c>/utxos</c> request with its scripted fault, everything else honestly.</summary>
    private sealed class FaultyWire : HttpMessageHandler
    {
        public readonly Node A = new(), B = new();
        public volatile Fault FaultA, FaultB;
        /// <summary>When set, only this address's coin listing is faulted.</summary>
        public volatile string? OnlyAddress;
        public int UtxoCallsA, UtxoCallsB;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var isA = request.RequestUri!.Host == "a.test";
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/utxos"))
            {
                if (isA) Interlocked.Increment(ref UtxoCallsA); else Interlocked.Increment(ref UtxoCallsB);
                var fault = isA ? FaultA : FaultB;
                var only = OnlyAddress;
                if (fault != Fault.None && (only == null || path.Contains(only)))
                {
                    switch (fault)
                    {
                        case Fault.Http500: return Reply(HttpStatusCode.InternalServerError, "{\"error\":\"boom\"}");
                        case Fault.Http502: return Reply(HttpStatusCode.BadGateway, "<html>502</html>");
                        case Fault.Http503: return Reply(HttpStatusCode.ServiceUnavailable, "{\"error\":\"index not ready\"}");
                        case Fault.Http429: return Reply(HttpStatusCode.TooManyRequests, "");
                        case Fault.EmptyOk: return Reply(HttpStatusCode.OK, "[]");
                        case Fault.NotJson: return Reply(HttpStatusCode.OK, "<html><body>502 Bad Gateway</body></html>");
                        case Fault.CutOffJson: return Reply(HttpStatusCode.OK, "[{\"txId\":\"" + F.TxId(0) + "\",\"outputIndex\":0,\"amo");
                        // What the per-attempt budget reports when a gateway accepts and never answers
                        // (RequestTimeoutHandler). Thrown at once: these tests are about what follows a
                        // timeout, and waiting one out on the wall clock made them depend on the load of
                        // the machine (review of 2026-12-23). The budget itself has its own tests.
                        case Fault.TimedOut: throw new TaskCanceledException("The request was not answered within its budget.", new TimeoutException());
                        case Fault.Unreachable: throw new HttpRequestException("unreachable");
                    }
                }
            }
            return await (isA ? A : B).HandleAsync(request, ct);
        }

        private static HttpResponseMessage Reply(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class FaultyWallet(LiteWalletService service, FaultyWire wire, IWalletStateStore store)
    {
        public LiteWalletService Service => service;
        public FaultyWire Wire => wire;
        public IWalletStateStore Store => store;
        public DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

        public void Fail(Fault a, Fault b = Fault.None, string? onlyAddress = null)
        {
            wire.OnlyAddress = onlyAddress;
            wire.FaultA = a;
            wire.FaultB = b;
        }

        public void Heal() => Fail(Fault.None);

        /// <summary>Both gateways come to list one more coin.</summary>
        public void Arrives(string address, string txId, int vout, long sats, int confs)
        {
            wire.A.Coin(address, txId, vout, sats, confs);
            wire.B.Coin(address, txId, vout, sats, confs);
        }
    }

    private const long OldCoinA = 1_000_000_000;   // fixture tx 0 → receive[0], 10 BLZ
    private const long OldCoinB = 250_000_000;     // fixture tx 10 → receive[1], 2.5 BLZ

    /// <summary>The composition root's handler chain (failover → per-attempt budget → size limit),
    /// the real client and verifier, both gateways HONEST and holding two old coins at 120
    /// confirmations: 10 BLZ on receive[0] and 2.5 BLZ on receive[1].</summary>
    private static async Task<FaultyWallet> OpenFaultyAsync(IWalletStateStore? store = null)
    {
        var wire = new FaultyWire();
        foreach (var node in new[] { wire.A, wire.B })
        {
            node.Coin(F.Receive0, F.TxId(0), 0, OldCoinA, confs: 120);
            node.Coin(F.Receive1, F.TxId(10), 0, OldCoinB, confs: 120);
        }
        var failover = new GatewayFailoverHandler([GatewayA.ToString(), GatewayB.ToString()],
            new RequestTimeoutHandler(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), new ResponseSizeLimitHandler(wire)));
        var indexer = new IndexerDataService(
            new HttpClient(failover) { BaseAddress = failover.Primary, Timeout = Timeout.InfiniteTimeSpan },
            NullLogger<IndexerDataService>.Instance);
        store ??= new InMemoryWalletStateStore();
        FaultyWallet? w = null;
        var service = GatewayWallet(indexer, store, () => w!.Now);
        w = new FaultyWallet(service, wire, store);
        await service.RestoreWalletAsync(F.Mnemonic);
        return w;
    }

    [Theory]
    // The preferred gateway says it cannot answer; the next one can. The read is whole.
    [InlineData(Fault.Http500, Fault.None, 2, true)]
    [InlineData(Fault.Http502, Fault.None, 2, true)]
    [InlineData(Fault.Http503, Fault.None, 2, true)]
    // It does not answer at all; the next one does (as before).
    [InlineData(Fault.TimedOut, Fault.None, 2, true)]
    [InlineData(Fault.Unreachable, Fault.None, 2, true)]
    // "Slow down" is an answer: nobody else is asked, and the read FAILED.
    [InlineData(Fault.Http429, Fault.None, 0, false)]
    // 200 with something that is not a listing: the read failed.
    [InlineData(Fault.NotJson, Fault.None, 0, false)]
    [InlineData(Fault.CutOffJson, Fault.None, 0, false)]
    // Nobody can answer (the phone lost its connection; both indexes are behind).
    [InlineData(Fault.TimedOut, Fault.TimedOut, 0, false)]
    [InlineData(Fault.Unreachable, Fault.Unreachable, 0, false)]
    [InlineData(Fault.Http503, Fault.Http503, 0, false)]
    [InlineData(Fault.Http500, Fault.Unreachable, 0, false)]
    // A gateway that says "200, no coins" is believed for that read — and still cannot make old coins new.
    [InlineData(Fault.EmptyOk, Fault.None, 0, true)]
    public async Task One_bad_poll_makes_no_old_coin_announce_itself(Fault a, Fault b, int rowsDuringFault, bool readWhole)
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);                                        // baseline: both old coins, silently
        await PollAsync(watcher);

        // ── one poll under the fault ──
        w.Fail(a, b);
        var during = await w.Service.ReadAllUtxosAsync();                // never throws, whatever the fault
        Assert.Equal((rowsDuringFault, readWhole), (during.Coins.Count, during.Complete));
        Assert.Equal(rowsDuringFault, (await w.Service.GetAllUtxosAsync()).Count);
        await PollAsync(watcher);
        Assert.Empty(events);

        // ── healthy again ──
        w.Heal();
        await PollAsync(watcher);                                        // the FIRST poll after the gap
        await PollAsync(watcher);

        Assert.Empty(events);                                            // was two: "Received … 120 conf", at once
        var after = await w.Service.ReadAllUtxosAsync();
        Assert.True(after.Complete);
        Assert.Equal(OldCoinA + OldCoinB, await w.Service.GetSpendableAsync());
    }

    [Theory]
    [InlineData(Fault.Http500)]
    [InlineData(Fault.Http503)]
    public async Task While_the_preferred_gateway_cannot_answer_the_next_one_is_read_and_the_balance_stands(Fault fault)
    {
        var w = await OpenFaultyAsync();
        Assert.Equal(OldCoinA + OldCoinB, await w.Service.GetSpendableAsync());
        var asked = w.Wire.UtxoCallsB;

        w.Fail(fault);

        Assert.Equal(OldCoinA + OldCoinB, await w.Service.GetSpendableAsync());   // was 0
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((OldCoinA + OldCoinB, false), (card.Spendable, card.Incomplete));
        Assert.True(w.Wire.UtxoCallsB > asked);                          // the healthy gateway was asked: it never was
        Assert.All(await w.Service.GetAllUtxosAsync(), u => Assert.Equal(GatewayB, u.Utxo.Source));   // and is named as the source
    }

    [Fact]
    public async Task Too_many_requests_is_not_taken_next_door()
    {
        var w = await OpenFaultyAsync();
        await w.Service.GetSpendableAsync();
        var (askedA, askedB) = (w.Wire.UtxoCallsA, w.Wire.UtxoCallsB);

        w.Fail(Fault.Http429);
        var read = await w.Service.ReadAllUtxosAsync();

        Assert.False(read.Complete);
        Assert.Equal(askedB, w.Wire.UtxoCallsB);                         // "slow down" was not dodged
        Assert.Equal(askedA + 2, w.Wire.UtxoCallsA);                     // one request per address, no retry
    }

    [Fact]
    public async Task One_addresss_read_failing_marks_the_read_as_part_and_announces_nothing_afterwards()
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Fail(Fault.Http429, onlyAddress: F.Receive1);
        var during = await w.Service.ReadAllUtxosAsync();
        Assert.False(during.Complete);
        Assert.Equal(F.TxId(0), Assert.Single(during.Coins).Utxo.TxId);  // receive[1]'s coin is missing…
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.Equal((OldCoinA, true), (card.Spendable, card.Incomplete));   // …and the card says the figure is short
        await PollAsync(watcher);

        w.Heal();
        await PollAsync(watcher);

        Assert.Empty(events);                                            // was "Received 2.5 BLZ · 120 conf"
        Assert.False((await w.Service.GetBalanceBreakdownAsync()).Incomplete);
    }

    [Theory]
    [InlineData(Fault.EmptyOk)]
    [InlineData(Fault.Http429)]
    public async Task Alternating_bad_and_good_answers_never_repeat_a_coin(Fault fault)
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            w.Fail(fault);
            await PollAsync(watcher);
            w.Heal();
            await PollAsync(watcher);
        }

        Assert.Empty(events);                                            // was two more every cycle
    }

    /// <summary>The start-up shape: the session's FIRST poll is the bad one.</summary>
    [Theory]
    [InlineData(Fault.Http503, Fault.Http503)]   // "index not ready" at launch, on both
    [InlineData(Fault.Http429, Fault.None)]
    [InlineData(Fault.NotJson, Fault.None)]
    public async Task A_failed_first_poll_is_not_the_baseline(Fault a, Fault b)
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;

        w.Fail(a, b);
        await PollAsync(watcher);
        w.Heal();
        await PollAsync(watcher);                                        // the first whole read: recorded, silently
        await PollAsync(watcher);
        Assert.Empty(events);                                            // was every coin in the wallet

        w.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        await PollAsync(watcher);
        await PollAsync(watcher);
        Assert.Equal((F.TxId(9), 1 * Blz), (Assert.Single(events).TxId, events[0].AmountSatoshis));
    }

    [Theory]
    [InlineData(Fault.Http429)]    // the read fails while the payment arrives
    [InlineData(Fault.EmptyOk)]    // the gateway says "no coins" while it arrives
    [InlineData(Fault.Http503)]    // the other gateway serves the read
    public async Task A_payment_that_arrives_during_a_bad_spell_is_announced_exactly_once(Fault fault)
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Fail(fault);
        w.Arrives(F.Receive0, F.TxId(9), 0, 1 * Blz, confs: 1);
        await PollAsync(watcher);
        w.Heal();
        for (var i = 0; i < 3; i++) await PollAsync(watcher);
        w.Fail(fault);
        await PollAsync(watcher);
        w.Heal();
        await PollAsync(watcher);

        var p = Assert.Single(events);
        Assert.Equal((F.TxId(9), F.Receive0, 1 * Blz, 1), (p.TxId, p.Address, p.AmountSatoshis, p.Confirmations));
    }

    [Fact]
    public async Task A_coin_proven_before_the_gap_is_still_proven_after_it_with_nothing_fetched_again()
    {
        var w = await OpenFaultyAsync();
        await w.Service.GetAllUtxosAsync();
        var fetched = (w.Wire.A.RawCalls + w.Wire.B.RawCalls, w.Wire.A.ProofCalls + w.Wire.B.ProofCalls);
        var remembered = await w.Store.GetVerifiedCoinsAsync();

        w.Fail(Fault.Http429);
        Assert.Empty(await w.Service.GetAllUtxosAsync());
        Assert.Equal(remembered, await w.Store.GetVerifiedCoinsAsync()); // the proofs are not forgotten
        w.Heal();
        var after = await w.Service.GetAllUtxosAsync();

        Assert.Equal(2, after.Count);
        Assert.All(after, u => Assert.True(u.Verified));
        Assert.Equal(fetched, (w.Wire.A.RawCalls + w.Wire.B.RawCalls, w.Wire.A.ProofCalls + w.Wire.B.ProofCalls));
    }

    // ════════════════════════ what a failed read says to the user ════════════════════════

    [Fact]
    public async Task A_failed_read_is_said_to_be_one_on_the_balance_card_and_by_a_send()
    {
        var w = await OpenFaultyAsync();
        Assert.False((await w.Service.GetBalanceBreakdownAsync()).Incomplete);

        w.Fail(Fault.Http429);
        var card = await w.Service.GetBalanceBreakdownAsync();
        Assert.True(card.Incomplete);                                    // was: nothing to tell it from an empty wallet
        Assert.Equal((0L, 0L, 0L, 0L), (card.Spendable, card.Unverified, card.UnconfirmedIncoming, card.ImmatureCoinbase));

        var send = await w.Service.SendAsync(F.Foreign, 1 * Blz);
        Assert.False(send.Success);
        Assert.Equal(LiteWalletService.CoinReadFailedMessage, send.Error);   // was "Insufficient spendable balance: 0 BLZ available"
        var max = await w.Service.SendMaxAsync(F.Foreign);
        Assert.False(max.Success);
        // Was "There are no spendable coins to send." Told to slow down, it went back for the
        // addresses, was told so again, and says that — not "check your connection".
        Assert.Contains("2 of this wallet's 2 addresses could still not be read after waiting", max.Error);
        Assert.Contains("Wait a minute before trying again", max.Error);
        Assert.Null(w.Wire.A.BroadcastHex);
        Assert.Null(w.Wire.B.BroadcastHex);

        w.Heal();
        Assert.False((await w.Service.GetBalanceBreakdownAsync()).Incomplete);
        var tooMuch = await w.Service.SendAsync(F.Foreign, 100 * Blz);
        Assert.Contains("Insufficient spendable balance: 12.5 BLZ available", tooMuch.Error);   // a whole read: the balance is the reason
    }

    [Fact]
    public async Task A_send_that_the_coins_read_do_not_cover_names_the_read_when_part_of_it_failed()
    {
        var w = await OpenFaultyAsync();
        w.Fail(Fault.Http429, onlyAddress: F.Receive1);

        var send = await w.Service.SendAsync(F.Foreign, 12 * Blz);       // needs the coin that could not be read

        Assert.False(send.Success);
        Assert.Equal(LiteWalletService.CoinReadFailedMessage, send.Error);   // was "Insufficient…: 10 BLZ available, 12 BLZ requested"
        Assert.Null(w.Wire.A.BroadcastHex);
    }

    [Fact]
    public async Task A_send_that_the_coins_read_DO_cover_goes_out_as_before()
    {
        var w = await OpenFaultyAsync();
        w.Fail(Fault.Http429, onlyAddress: F.Receive1);

        var send = await w.Service.SendAsync(F.Foreign, 3 * Blz);        // receive[0]'s proven coin covers it

        Assert.True(send.Success, send.Error);
        var tx = Transaction.Parse(w.Wire.A.BroadcastHex!, BlazecoinNetwork.Instance);
        Assert.Equal(F.TxId(0), Assert.Single(tx.Inputs).PrevOut.Hash.ToString());
    }

    [Fact]
    public async Task A_wallet_service_not_handed_the_lookup_takes_every_answer_as_an_answer()
    {
        // The stated fallback: built by hand over a reader alone, a failed read cannot be told
        // from an empty one. Every head is handed the lookup (AddLiteWalletCompositionTests).
        var wire = new FaultyWire();
        var indexer = new IndexerDataService(new HttpClient(wire) { BaseAddress = GatewayA }, NullLogger<IndexerDataService>.Instance);
        var service = new LiteWalletService(new MemoryVault(), indexer);
        await service.RestoreWalletAsync(F.Mnemonic);

        wire.FaultA = Fault.Http500;

        Assert.True((await service.ReadAllUtxosAsync()).Complete);
    }

    // ════════════════════════ the coins this session just spent ════════════════════════

    [Theory]
    [InlineData(Fault.Http429, Fault.None)]              // the read fails outright
    [InlineData(Fault.Unreachable, Fault.Unreachable)]
    [InlineData(Fault.NotJson, Fault.None)]
    public async Task A_failed_read_does_not_bring_back_the_coins_this_session_just_spent(Fault a, Fault b)
    {
        var w = await OpenFaultyAsync();
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        var sent = await w.Service.SendAsync(F.Foreign, 12 * Blz);       // needs both coins
        Assert.True(sent.Success, sent.Error);
        // The gateways have not folded the spend in yet: they still list both coins.
        Assert.Equal(0, await w.Service.GetSpendableAsync());
        await PollAsync(watcher);

        w.Fail(a, b);                                                    // one failed read
        Assert.False((await w.Service.ReadAllUtxosAsync()).Complete);
        w.Heal();

        // Seconds later, well inside the two minutes the coins are kept out for.
        Assert.Empty(await w.Service.GetAllUtxosAsync());                // was both coins, back
        Assert.Equal(0, await w.Service.GetSpendableAsync());            // was 12.5 BLZ
        await PollAsync(watcher);
        Assert.Empty(events);                                            // was two "Received"
    }

    [Fact]
    public async Task A_second_send_after_a_failed_read_does_not_pick_the_inputs_already_spent()
    {
        var w = await OpenFaultyAsync();
        var first = await w.Service.SendAsync(F.Foreign, 9 * Blz);       // takes the 10 BLZ coin (largest first)
        Assert.True(first.Success, first.Error);
        var firstTx = Transaction.Parse(w.Wire.A.BroadcastHex!, BlazecoinNetwork.Instance);
        Assert.Equal(F.TxId(0), Assert.Single(firstTx.Inputs).PrevOut.Hash.ToString());

        w.Fail(Fault.Http429);                                           // one failed read…
        await w.Service.GetSpendableAsync();
        w.Heal();                                                        // …and the gateways still list the spent coin

        Assert.Equal(OldCoinB, await w.Service.GetSpendableAsync());     // was 12.5 BLZ: the spent coin counted again
        var second = await w.Service.SendAsync(F.Foreign, 2 * Blz);
        Assert.True(second.Success, second.Error);
        var secondTx = Transaction.Parse(w.Wire.A.BroadcastHex!, BlazecoinNetwork.Instance);
        Assert.Equal(F.TxId(10), Assert.Single(secondTx.Inputs).PrevOut.Hash.ToString());   // was fixture tx 0 again: a double spend

        var third = await w.Service.SendAsync(F.Foreign, 1 * Blz);       // and now nothing is left to pick
        Assert.False(third.Success);
        Assert.Contains("Insufficient spendable balance: 0 BLZ available", third.Error);
    }

    [Fact]
    public async Task A_send_while_the_read_is_failing_does_not_pick_the_inputs_already_spent_either()
    {
        var w = await OpenFaultyAsync();
        Assert.True((await w.Service.SendAsync(F.Foreign, 9 * Blz)).Success);
        var firstHex = w.Wire.A.BroadcastHex;

        // receive[1] cannot be read; receive[0] is, and still lists the coin just spent.
        w.Fail(Fault.Http429, onlyAddress: F.Receive1);
        var second = await w.Service.SendAsync(F.Foreign, 2 * Blz);

        Assert.False(second.Success);
        Assert.Equal(LiteWalletService.CoinReadFailedMessage, second.Error);
        Assert.Equal(firstHex, w.Wire.A.BroadcastHex);                   // nothing more went out
    }

    [Fact]
    public async Task A_whole_read_that_no_longer_lists_the_spent_coin_is_what_ends_the_hiding()
    {
        var w = await OpenFaultyAsync();
        Assert.True((await w.Service.SendAsync(F.Foreign, 9 * Blz)).Success);
        Assert.Equal(F.TxId(10), Assert.Single(await w.Service.GetAllUtxosAsync()).Utxo.TxId);   // hidden

        // The gateways catch up: the spent coin leaves their listings, and one whole read sees that.
        var listed = w.Wire.A.Coins[F.Receive0];
        w.Wire.A.Coins[F.Receive0] = [];
        w.Wire.B.Coins[F.Receive0] = [];
        Assert.Single(await w.Service.GetAllUtxosAsync());

        // From here the gateway's listing stands again, as it always did after catching up.
        w.Wire.A.Coins[F.Receive0] = listed;
        w.Wire.B.Coins[F.Receive0] = listed;
        Assert.Equal(2, (await w.Service.GetAllUtxosAsync()).Count);
    }
}

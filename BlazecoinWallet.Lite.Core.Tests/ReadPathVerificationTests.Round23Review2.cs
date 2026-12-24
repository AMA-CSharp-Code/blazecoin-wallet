using System.Net;
using BlazecoinWallet.Lite.Data;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using F = BlazecoinWallet.Lite.Tests.MinedBlockFixture;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// The second review of 2026-12-23, end to end over the production read path:
/// <list type="bullet">
/// <item>old coins on addresses that JOIN the wallet after the watcher's baseline — found by a
/// restore's discovery, loaded at unlock, or reached by the look-ahead — were announced as
/// received, while a payment to an address the user has just revealed must go on being announced;</item>
/// <item>"send everything", the move to post-quantum and the Provenance page refused whenever one
/// address could not be read, which a wallet of many addresses meets all the time at the gateway's
/// limit of 240 reads a minute.</item>
/// </list>
/// </summary>
public partial class ReadPathVerificationTests
{
    /// <summary>Runs a hook before a request reaches the gateway: how a test gets a poll in at an exact moment.</summary>
    private sealed class Hooked(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public Func<HttpRequestMessage, Task>? Before;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Before is { } hook) await hook(request);
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>The state store, with a hook run when the saved address position is read (the unlock's load).</summary>
    private sealed class HookedStore : IWalletStateStore
    {
        private readonly InMemoryWalletStateStore _inner = new();
        public Func<Task>? BeforePositionIsRead;
        public async Task<int> GetRevealedAddressCountAsync()
        {
            if (BeforePositionIsRead is { } hook) { BeforePositionIsRead = null; await hook(); }
            return await _inner.GetRevealedAddressCountAsync();
        }
        public Task SetRevealedAddressCountAsync(int count) => _inner.SetRevealedAddressCountAsync(count);
        public Task<int> GetChangeAddressCountAsync() => _inner.GetChangeAddressCountAsync();
        public Task SetChangeAddressCountAsync(int count) => _inner.SetChangeAddressCountAsync(count);
        public Task<string?> GetVerifiedCheckpointAsync() => _inner.GetVerifiedCheckpointAsync();
        public Task SetVerifiedCheckpointAsync(string value) => _inner.SetVerifiedCheckpointAsync(value);
        public Task<string?> GetHeaderAnchorsAsync() => _inner.GetHeaderAnchorsAsync();
        public Task SetHeaderAnchorsAsync(string value) => _inner.SetHeaderAnchorsAsync(value);
        public Task<bool> GetBackupVerifiedAsync() => _inner.GetBackupVerifiedAsync();
        public Task SetBackupVerifiedAsync(bool verified) => _inner.SetBackupVerifiedAsync(verified);
        public Task<int> GetPqAddressCountAsync() => _inner.GetPqAddressCountAsync();
        public Task SetPqAddressCountAsync(int count) => _inner.SetPqAddressCountAsync(count);
        public Task<string?> GetVerifiedCoinsAsync() => _inner.GetVerifiedCoinsAsync();
        public Task SetVerifiedCoinsAsync(string value) => _inner.SetVerifiedCoinsAsync(value);
        public Task ClearAsync() => _inner.ClearAsync();
    }

    /// <summary>A gateway holding two OLD coins, 5,000 blocks deep: 10 BLZ on receive[0], 2.5 BLZ on receive[1].</summary>
    private static Gateway WithTwoOldCoins()
    {
        var gateway = new Gateway();
        gateway.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000);
        gateway.Coin(F.Receive1, F.TxId(10), 0, 250_000_000, confs: 5000);
        return gateway;
    }

    private static IndexerDataService Over(HttpMessageHandler wire) =>
        new(new HttpClient(wire) { BaseAddress = new Uri("https://gw.test/") }, NullLogger<IndexerDataService>.Instance);

    // ════════════════════════ 1. addresses that join the wallet after the baseline ════════════════════════

    [Fact]
    public async Task A_poll_that_lands_inside_a_restores_discovery_does_not_make_the_coins_it_finds_announce()
    {
        // The layout's watcher is already ticking when the phrase is restored. The wallet is "unlocked"
        // from the first moment, with one address; discovery then finds the rest.
        var wire = new Hooked(WithTwoOldCoins());
        var service = GatewayWallet(Over(wire), new InMemoryWalletStateStore(), () => DateTime.UtcNow, guardOnClock: false);
        var (watcher, events) = Watch(service);
        using var _ = watcher;
        var polls = 0;
        wire.Before = async request =>
        {
            // The first question discovery asks: a poll fires right then.
            if (request.RequestUri!.AbsolutePath.Contains("/address/") && Interlocked.Exchange(ref polls, 1) == 0)
                await PollAsync(watcher);
        };

        await service.RestoreWalletAsync(F.Mnemonic);
        Assert.Equal(1, polls);
        Assert.Equal(2, service.RevealedCount);

        for (var i = 0; i < 3; i++) await PollAsync(watcher);

        Assert.Empty(events);                                            // was "Received 2.5 BLZ · 5000 conf": receive[1]'s old coin
    }

    [Fact]
    public async Task A_poll_between_unlock_and_the_load_of_the_saved_address_position_does_the_same()
    {
        var store = new HookedStore();
        await store.SetRevealedAddressCountAsync(2);                     // an earlier session's position
        var indexer = Over(WithTwoOldCoins());
        var verifier = new LiteTxVerifier(indexer);
        var service = new LiteWalletService(new MemoryVault { Stored = F.Mnemonic }, indexer, indexer, null, null, verifier, store, null, indexer,
            new ChainCheckQueue { Pace = TimeSpan.Zero }, null, utxoLookup: indexer);
        var (watcher, events) = Watch(service);
        using var _ = watcher;
        var polled = false;
        store.BeforePositionIsRead = async () => { polled = true; await PollAsync(watcher); };   // unlocked, position not loaded yet

        Assert.True(await service.UnlockAsync());
        Assert.True(polled);
        Assert.Equal(2, service.RevealedCount);

        for (var i = 0; i < 3; i++) await PollAsync(watcher);

        Assert.Empty(events);                                            // was receive[1]'s old coin, "received"
    }

    [Fact]
    public async Task An_address_the_look_ahead_adds_brings_its_old_coins_in_silently()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000));   // a restore told of slot 0 only
        w.Gateway.Coin(F.Receive1, F.TxId(10), 0, 250_000_000, confs: 5000);                    // an honest gateway now
        await NewSessionAsync(w);
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;

        await PollAsync(watcher);                                        // the baseline; this first read starts the look-ahead
        await w.Service.WhenLookAheadIdleAsync();
        Assert.Equal(2, w.Service.RevealedCount);
        await w.Service.WhenVerificationIdleAsync();
        for (var i = 0; i < 3; i++) await PollAsync(watcher);

        Assert.Empty(events);                                            // was "Received 2.5 BLZ · 5000 conf"
        Assert.Equal(TenBlz + 250_000_000, await w.Service.GetSpendableAsync());   // the coins are the wallet's all the same
    }

    [Fact]
    public async Task A_payment_to_an_address_the_user_has_just_revealed_is_announced_by_the_first_read_of_it()
    {
        // The reason the notice exists: Receive → a FRESH address → the payer pays within seconds →
        // the next poll, up to 30 s later, is the first read of that address.
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        var (revealed, error) = await w.Service.RevealNextAddressAsync();
        Assert.True(revealed, error);
        Assert.Equal(F.Receive1, w.Service.Address);
        w.Gateway.Coin(F.Receive1, F.TxId(10), 0, 250_000_000, confs: 1);   // paid before any poll has read the new address
        await PollAsync(watcher);
        await PollAsync(watcher);

        var p = Assert.Single(events);                                   // once
        Assert.Equal((F.TxId(10), F.Receive1, 250_000_000L, 1), (p.TxId, p.Address, p.AmountSatoshis, p.Confirmations));
    }

    [Fact]
    public async Task An_address_revealed_as_new_that_turns_out_to_hold_an_old_coin_does_not_announce_it()
    {
        // The same phrase was used elsewhere: the "next" address already has history. The wallet looks
        // when it reveals the address, and what it finds there then is not a payment arriving.
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        w.Gateway.Coins[F.Receive1] = [];
        w.Gateway.Coin(F.Receive1, F.TxId(10), 0, 250_000_000, confs: 5000);
        w.Gateway.Summaries.TryRemove(F.Receive1, out var hidden);       // listed, though discovery was never told
        Assert.NotNull(hidden);
        Assert.True((await w.Service.RevealNextAddressAsync()).Ok);
        for (var i = 0; i < 3; i++) await PollAsync(watcher);

        Assert.Empty(events);                                            // was "Received 2.5 BLZ · 5000 conf"
    }

    [Fact]
    public async Task The_change_of_our_own_send_on_an_address_first_used_for_it_is_not_announced()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000));
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        await PollAsync(watcher);

        var sent = await w.Service.SendAsync(F.Foreign, 4 * Blz);        // 6 BLZ of change, to an address first used now
        Assert.True(sent.Success, sent.Error);
        var change = Assert.Single(w.Service.PqAddresses);
        w.Gateway.Coins[F.Receive0] = [];
        w.Gateway.Coin(change, sent.TxId!, 1, 6 * Blz, confs: 0);
        await PollAsync(watcher);
        await PollAsync(watcher);
        Assert.Empty(events);                                            // our own change is nobody's incoming payment

        w.Gateway.Coin(change, new string('c', 64), 0, 3 * Blz, confs: 0);   // somebody else pays that address later
        await PollAsync(watcher);
        Assert.Equal(new string('c', 64), Assert.Single(events).TxId);
    }

    [Fact]
    public async Task Only_an_address_the_user_asked_for_and_the_wallet_saw_empty_is_called_fresh()
    {
        var w = await OpenAsync(gw => gw.Coin(F.Receive0, F.TxId(0), 0, TenBlz, confs: 5000));
        var read = await w.Service.ReadAllUtxosAsync();
        Assert.Empty(read.FreshAddresses);                               // found by the restore: it has history
        Assert.Equal([F.Receive0], read.ReadAddresses);

        Assert.True((await w.Service.RevealNextAddressAsync()).Ok);      // "show me a new address"
        read = await w.Service.ReadAllUtxosAsync();
        Assert.Equal([F.Receive1], read.FreshAddresses);
        Assert.Equal([F.Receive0, F.Receive1], read.ReadAddresses);      // reached, though it holds nothing

        var (revealed, error) = await w.Service.RevealNextPqAddressAsync();   // the same for a post-quantum address
        Assert.True(revealed, error);
        read = await w.Service.ReadAllUtxosAsync();
        Assert.Equal(new[] { F.Receive1, w.Service.PqAddress! }.Order(), read.FreshAddresses.Order());
        Assert.Contains(w.Service.PqAddress!, read.ReadAddresses);

        w.Service.Lock();                                                // what was fresh was fresh for that unlocked wallet
        Assert.True(await w.Service.UnlockAsync());
        Assert.Empty((await w.Service.ReadAllUtxosAsync()).FreshAddresses);
    }

    [Fact]
    public async Task An_address_that_could_not_be_looked_at_when_it_was_revealed_is_not_called_fresh()
    {
        var w = await OpenFaultyAsync();
        var third = LiteHdWallet.Restore(F.Mnemonic).GetReceiveAddress(2);
        w.Fail(Fault.Http429, onlyAddress: third);

        Assert.True((await w.Service.RevealNextAddressAsync()).Ok);
        Assert.Equal(third, w.Service.Address);
        w.Heal();

        Assert.Empty((await w.Service.ReadAllUtxosAsync()).FreshAddresses);   // nobody saw it empty
    }

    // ════════════════════════ 2. a wallet of many addresses, at the gateway's limit ════════════════════════

    /// <summary>The gateway's read limit as it enforces it: so many requests in each minute of the
    /// clock, the rest answered 429 with the seconds left in the minute.</summary>
    private sealed class ReadLimit(HttpMessageHandler inner, Func<DateTime> clock) : DelegatingHandler(inner)
    {
        public int PerMinute = 240;
        public bool Enforced;
        public bool SaysWhenToComeBack = true;
        public int Served, Refused;
        private long _minute = -1;
        private int _used;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!Enforced) return base.SendAsync(request, ct);
            lock (this)
            {
                var now = clock();
                var minute = now.Ticks / TimeSpan.TicksPerMinute;
                if (minute != _minute) { _minute = minute; _used = 0; }
                if (_used >= PerMinute)
                {
                    Refused++;
                    var refusal = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    if (SaysWhenToComeBack)
                        refusal.Headers.RetryAfter = new(TimeSpan.FromSeconds(60 - now.Second));
                    return Task.FromResult(refusal);
                }
                _used++;
                Served++;
            }
            return base.SendAsync(request, ct);
        }
    }

    private const int ManyAddresses = 150;

    private sealed class BigWallet(LiteWalletService service, ReadLimit limit, Gateway gateway)
    {
        public LiteWalletService Service => service;
        public ReadLimit Limit => limit;
        public Gateway Gateway => gateway;
        public DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        /// <summary>Every wait the wallet made before going back for addresses it could not read.</summary>
        public readonly List<TimeSpan> Waited = [];
    }

    /// <summary>A wallet of 150 used addresses, its two coins already proven, read through a gateway
    /// that enforces the limit from here on.</summary>
    private static async Task<BigWallet> OpenBigWalletAsync()
    {
        var gateway = WithTwoOldCoins();
        var keys = LiteHdWallet.Restore(F.Mnemonic);
        for (var i = 0; i < ManyAddresses; i++) gateway.Used(keys.GetReceiveAddress(i));
        BigWallet? w = null;
        var limit = new ReadLimit(gateway, () => w!.Now);
        var service = GatewayWallet(Over(limit), new InMemoryWalletStateStore(), () => w!.Now, guardOnClock: false);
        w = new BigWallet(service, limit, gateway);
        // The wallet's waits move this test's clock, which is the gateway's too.
        service.RereadPause = (wait, _) => { w.Waited.Add(wait); w.Now += wait; return Task.CompletedTask; };
        await service.RestoreWalletAsync(F.Mnemonic);
        Assert.Equal(ManyAddresses, service.RevealedCount);
        Assert.Equal(TenBlz + 250_000_000, await service.GetSpendableAsync());
        limit.Enforced = true;
        return w;
    }

    [Theory]
    [InlineData(true)]     // the gateway says how long is left in its window (Retry-After)
    [InlineData(false)]    // a gateway that says only "429": the wallet waits by its own steps
    public async Task Send_max_from_a_wallet_of_150_addresses_completes_at_240_reads_a_minute(bool gatewaySaysWhen)
    {
        var w = await OpenBigWalletAsync();
        w.Limit.SaysWhenToComeBack = gatewaySaysWhen;
        var (watcher, events) = Watch(w.Service);
        using var _ = watcher;
        var max = await w.Service.GetMaxSendAsync();                     // the Send page opens: one read of every address
        Assert.Equal(TenBlz + 250_000_000, max.Sendable);
        Assert.False(max.Incomplete);
        Assert.Equal((150, 0), (w.Limit.Served, w.Limit.Refused));

        // While the wallet waits to go back for missed addresses, the watcher's timer fires.
        var wait = w.Service.RereadPause;
        var watcherRequests = 0;
        w.Service.RereadPause = async (time, ct) =>
        {
            var before = w.Limit.Served + w.Limit.Refused;
            Assert.True(w.Service.ReadingForUser);
            await PollAsync(watcher);
            watcherRequests += w.Limit.Served + w.Limit.Refused - before;
            await wait(time, ct);
        };

        // Confirm, seconds later: the same 150 reads again. 240 a minute lets 90 of them through.
        var sent = await w.Service.SendMaxAsync(F.Foreign, reviewedSatoshis: max.Sendable);

        Assert.True(sent.Success, sent.Error);                           // was "Your coins could not all be read just now …"
        var tx = Transaction.Parse(w.Gateway.BroadcastHex!, BlazecoinNetwork.Instance);
        Assert.Equal(2, tx.Inputs.Count);
        Assert.Equal(TenBlz + 250_000_000, tx.Outputs.Sum(o => o.Value.Satoshi));
        Assert.False(w.Service.ReadingForUser);
        Assert.Equal(0, watcherRequests);                                // the watcher stood aside: not one request of its own
        Assert.Empty(events);

        // MEASURED. One wait for the window to turn, then only the 60 missed addresses again.
        if (gatewaySaysWhen)
        {
            Assert.Equal([TimeSpan.FromSeconds(61)], w.Waited);          // the 60 s the gateway named, and one over
            Assert.Equal(60, w.Limit.Refused);                           // the first pass's; none after
        }
        else
        {
            Assert.Equal(PacedReread.Steps, w.Waited);                   // 3 + 7 + 20 + 32 = 62 s
            Assert.Equal(60 + 3, w.Limit.Refused);                       // and one ask in each round that came too soon
        }
        Assert.Equal(150 + 90 + 60 + 5, w.Limit.Served);                 // the two reads, the 60 gone back for, and the send's own five
    }

    [Fact]
    public async Task Without_going_back_for_them_150_addresses_cannot_be_read_twice_in_a_minute()
    {
        // The control for the figures above: an ordinary read, which does not wait.
        var w = await OpenBigWalletAsync();
        Assert.True((await w.Service.ReadAllUtxosAsync()).Complete);

        var second = await w.Service.ReadAllUtxosAsync();

        Assert.False(second.Complete);
        Assert.Equal(60, second.UnreadAddresses.Count);
        Assert.Empty(w.Waited);
        Assert.True((await w.Service.GetMaxSendAsync()).Incomplete);
    }

    [Fact]
    public async Task The_move_to_post_quantum_from_a_wallet_of_150_addresses_completes_at_240_reads_a_minute()
    {
        var w = await OpenBigWalletAsync();
        Assert.Equal(TenBlz + 250_000_000, (await w.Service.GetBalanceBreakdownAsync()).SpendableLegacy);   // Home shows the button: one read

        var move = await w.Service.MoveLegacyToPostQuantumAsync();

        Assert.True(move.Success, move.Error);                           // was "Your coins could not all be read just now …"
        Assert.Equal((2, TenBlz + 250_000_000, 0), (move.MovedCoins, move.MovedSatoshis, move.RemainingLegacyCoins));
        // MEASURED. ONE read of the wallet for the move (it was two: 300 requests, never whole in one
        // minute), 60 of its addresses gone back for after the window turned.
        Assert.Equal([TimeSpan.FromSeconds(61)], w.Waited);
        Assert.Equal(60, w.Limit.Refused);
        Assert.Equal(150 + 90 + 60 + 5, w.Limit.Served);
    }
}

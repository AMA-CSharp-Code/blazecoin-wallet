using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using BlazecoinWallet.Lite.Data;
using BlazecoinWallet.Lite.Pq;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;
using NBitcoin.DataEncoders;
using Fixture = BlazecoinWallet.Lite.Tests.ManyCoinBlockFixture;

namespace BlazecoinWallet.Lite.Tests;

/// <summary>
/// Bug-bounty report 2026-12-23: "Recover an Old Wallet" and a key with many coins. With the user's own
/// node the sweep picked every coin, so a key with 700 was offered whole and then failed for ever with
/// "The transaction would be 102,947 bytes…". Now one sweep takes what one transaction can carry (668
/// coins of a compressed key, 550 of an uncompressed one; 400 where each has to be proven first) and
/// says what waits for the next. Found beside it: a wallet with no coin of its own on its own node did
/// not know the fork was active; a transaction too big for the legacy builder came out as an exception;
/// and the refusal for too many coins spoke of post-quantum coins to a wallet that held none.
/// </summary>
public class BountyRound23SweepTests
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    private static readonly Network Net = BlazecoinNetwork.Instance;
    private static readonly LiteHdWallet W = LiteHdWallet.Restore(TestMnemonic);

    /// <summary>The most coins of one old key a single transaction has room for.</summary>
    private static int Most(bool compressed) => compressed ? 668 : 550;

    private sealed class MemoryVault : ISeedVault
    {
        public string? Stored = TestMnemonic;
        public Task<bool> HasWalletAsync() => Task.FromResult(Stored != null);
        public Task SaveMnemonicAsync(string m) { Stored = m; return Task.CompletedTask; }
        public Task<string?> LoadMnemonicAsync() => Task.FromResult(Stored);
        public Task ClearAsync() { Stored = null; return Task.CompletedTask; }
    }

    /// <summary>A source with no verifier behind it (how the user's own node is read): per-address coins.</summary>
    private sealed class PlainReader : IChainReader
    {
        public readonly Dictionary<string, List<LiteChainUtxo>> Utxos = new(StringComparer.Ordinal);
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => false;
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default)
            => Task.FromResult(Utxos.ContainsKey(a) ? new LiteAddressSummary(0, 0, 0, 1) : null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteChainUtxo>>(Utxos.TryGetValue(a, out var l) ? l.ToList() : []);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private sealed class CapturingRelay : ITxRelay
    {
        public readonly List<string> Sent = [];
        public Task<LiteBroadcastResult> BroadcastAsync(string hex, CancellationToken ct = default)
        {
            Sent.Add(hex);
            return Task.FromResult(LiteBroadcastResult.Ok(Transaction.Parse(hex, Net).GetHash().ToString()));
        }
    }

    /// <summary>The key's first <paramref name="count"/> coins as a node lists them: mined at <paramref name="height"/>,
    /// ten confirmations (so the tip they imply is <paramref name="height"/> + 9).</summary>
    private static List<LiteChainUtxo> Coins(int count, long height = 100, char tag = 'd') =>
        Enumerable.Range(0, count).Select(i => new LiteChainUtxo(new string(tag, 64), i, Fixture.ValueOf(i), 10, height, false)).ToList();

    /// <summary>The wallet reading from a source with no verifier: the user's own node.</summary>
    /// <param name="postFork">True: the fork is active at the wallet's tip, as on mainnet, and the wallet has a coin
    /// of its own to know it by. False: no fork height, so everything is legacy.</param>
    private static async Task<(LiteWalletService Svc, PlainReader Reader, CapturingRelay Relay)> OwnNodeAsync(bool postFork)
    {
        var reader = new PlainReader();
        var relay = new CapturingRelay();
        var svc = new LiteWalletService(new MemoryVault(), reader, relay, stateStore: new InMemoryWalletStateStore())
        { PqActivationHeight = postFork ? 100 : null };
        if (postFork) reader.Utxos[W.GetReceiveAddress(0)] = [new LiteChainUtxo(new string('a', 64), 0, 5_000, 10, 100, false)];
        await svc.UnlockAsync();
        return (svc, reader, relay);
    }

    /// <summary>The wallet reading from a gateway, with the real verifier: every coin is proven before it counts.</summary>
    private static async Task<(LiteWalletService Svc, Fixture.GatewayReader Reader, CapturingRelay Relay)> GatewayAsync(bool postFork)
    {
        var reader = new Fixture.GatewayReader();
        var relay = new CapturingRelay();
        var svc = new LiteWalletService(new MemoryVault(), reader, relay, null, null, new LiteTxVerifier(reader),
            new InMemoryWalletStateStore(), null, null, new ChainCheckQueue { Pace = TimeSpan.Zero }, null)
        { PqActivationHeight = postFork ? 0 : null };
        await svc.UnlockAsync();
        return (svc, reader, relay);
    }

    private static string Destination(bool postFork) => postFork ? W.GetPqAddress(0) : W.GetReceiveAddress(0);

    /// <summary>The transaction is standard, has one output, and that output pays the wallet's address of the
    /// expected kind exactly <paramref name="satoshis"/> (the chain has no fee).</summary>
    private static void AssertSweeps(Transaction tx, int coins, long satoshis, bool postFork)
    {
        Assert.Equal(coins, tx.Inputs.Count);
        Assert.True(tx.GetSerializedSize() <= PqScript.MaxStandardTxBytes, $"{tx.GetSerializedSize():N0} bytes");
        var output = Assert.Single(tx.Outputs);
        Assert.Equal(satoshis, output.Value.Satoshi);
        Assert.Equal(Encoders.Hex.EncodeData(LiteTxVerifier.ScriptForAddress(Destination(postFork))!), output.ScriptPubKey.ToHex());
    }

    /// <summary>The chain moves on: what the transaction spent is no longer listed.</summary>
    private static void Confirm(Dictionary<string, List<LiteChainUtxo>> listed, Transaction tx)
    {
        var spent = tx.Inputs.Select(i => (i.PrevOut.Hash.ToString(), (int)i.PrevOut.N)).ToHashSet();
        foreach (var coins in listed.Values) coins.RemoveAll(u => spent.Contains((u.TxId, u.OutputIndex)));
    }

    // ════════════════════════ the user's own node: what one transaction carries ════════════════════════

    [Theory]
    [InlineData(true, true)]      // compressed key, BQ… destination: the report
    [InlineData(true, false)]     // compressed key, legacy destination
    [InlineData(false, true)]     // uncompressed key (a 2014 paper wallet), BQ… destination
    [InlineData(false, false)]
    public async Task On_ones_own_node_a_key_with_700_coins_is_swept_in_two_passes(bool compressed, bool postFork)
    {
        var (svc, reader, relay) = await OwnNodeAsync(postFork);
        var address = Fixture.AddressOf(compressed);
        var wif = Fixture.WifOf(compressed);
        reader.Utxos[address] = Coins(700);
        var most = Most(compressed);
        long largest = Fixture.Sum(700 - most, most), rest = Fixture.Sum(0, 700 - most);

        var check = await svc.CheckWifAsync(wif);

        Assert.True(check.Valid, check.Error);
        Assert.Equal(700, check.UtxoCount);
        Assert.Equal(largest, check.SpendableSatoshis);                         // was: all 700, which no transaction can carry
        Assert.Equal(rest, check.BeyondOneSweepSatoshis);                       // and the page is told what waits
        Assert.Equal(0, check.UnverifiedSatoshis);                              // nothing failed a check: that figure is not for these
        Assert.Null(check.UnverifiedReason);

        var first = await svc.SweepWifAsync(wif);

        Assert.True(first.Success, first.Error);                                // was: "The transaction would be 102,947 bytes…", every time
        var tx1 = Transaction.Parse(Assert.Single(relay.Sent), Net);
        AssertSweeps(tx1, most, largest, postFork);
        Assert.DoesNotContain(tx1.Inputs, i => i.PrevOut.N < 700 - most);       // the smallest coins are the ones that wait

        Confirm(reader.Utxos, tx1);
        var again = await svc.CheckWifAsync(wif);

        Assert.Equal(700 - most, again.UtxoCount);
        Assert.Equal(rest, again.SpendableSatoshis);
        Assert.Equal(0, again.BeyondOneSweepSatoshis);

        var second = await svc.SweepWifAsync(wif);

        Assert.True(second.Success, second.Error);
        AssertSweeps(Transaction.Parse(relay.Sent[1], Net), 700 - most, rest, postFork);
        Confirm(reader.Utxos, Transaction.Parse(relay.Sent[1], Net));
        Assert.Equal(0, (await svc.CheckWifAsync(wif)).UtxoCount);              // nothing is left on the key
        Assert.Equal(2, relay.Sent.Count);
    }

    [Theory]
    // A compressed key: 668 coins fit.
    [InlineData(true, true, 667, 667)]
    [InlineData(true, true, 668, 668)]
    [InlineData(true, true, 669, 668)]
    [InlineData(true, false, 667, 667)]
    [InlineData(true, false, 668, 668)]
    [InlineData(true, false, 669, 668)]
    // An uncompressed key: its inputs are 180 bytes, not 148, so 550 fit.
    [InlineData(false, true, 549, 549)]
    [InlineData(false, true, 550, 550)]
    [InlineData(false, true, 551, 550)]
    [InlineData(false, false, 549, 549)]
    [InlineData(false, false, 550, 550)]
    [InlineData(false, false, 551, 550)]
    public async Task On_ones_own_node_one_sweep_takes_what_one_transaction_carries_and_no_more(bool compressed, bool postFork, int coins, int swept)
    {
        var (svc, reader, relay) = await OwnNodeAsync(postFork);
        reader.Utxos[Fixture.AddressOf(compressed)] = Coins(coins);
        var largest = Fixture.Sum(coins - swept, swept);

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed));
        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed));

        Assert.Equal(largest, check.SpendableSatoshis);
        Assert.Equal(Fixture.Sum(0, coins - swept), check.BeyondOneSweepSatoshis);
        Assert.Equal(0, check.UnverifiedSatoshis);
        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), swept, largest, postFork);
    }

    [Fact]
    public async Task What_waits_for_the_next_sweep_is_counted_apart_from_coins_still_maturing_or_unconfirmed()
    {
        var (svc, reader, relay) = await OwnNodeAsync(postFork: true);
        var coins = Coins(700);
        coins.Add(new LiteChainUtxo(new string('c', 64), 0, 50_000_000, Confirmations: 5, BlockHeight: 105, IsCoinbase: true));   // freshly mined
        coins.Add(new LiteChainUtxo(new string('b', 64), 0, 70_000_000, Confirmations: 0, BlockHeight: 0, IsCoinbase: false));    // not mined yet
        reader.Utxos[Fixture.AddressOf(compressed: true)] = coins;

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed: true));

        Assert.Equal(702, check.UtxoCount);
        Assert.Equal(Fixture.Sum(32, 668), check.SpendableSatoshis);            // neither takes a place in the transaction
        Assert.Equal(Fixture.Sum(0, 32), check.BeyondOneSweepSatoshis);
        Assert.Equal(50_000_000, check.ImmatureSatoshis);
        Assert.Equal(70_000_000, check.UnconfirmedSatoshis);
        Assert.Equal(0, check.UnverifiedSatoshis);

        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed: true));

        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), 668, Fixture.Sum(32, 668), postFork: true);
    }

    // ════════════════════════ the room in one transaction, for an old key ════════════════════════

    [Fact]
    public void The_room_for_an_old_key_is_668_compressed_inputs_or_550_uncompressed_ones()
    {
        var address = Fixture.AddressOf(compressed: true);
        static int Fill(TransactionRoom room, string a) { var n = 0; while (room.HasRoomFor(a)) { room.Take(a); n++; } return n; }

        Assert.Equal(668, Fill(TransactionRoom.ForLegacyKey(compressed: true), address));
        Assert.Equal(550, Fill(TransactionRoom.ForLegacyKey(compressed: false), address));
        Assert.Equal(668, Fill(new TransactionRoom(), address));                // the wallet's own keys are compressed: nothing changes for them
        Assert.Equal(668, TransactionRoom.MostLegacyInputs);
        Assert.Equal(PqScript.MaxPqInputsPerStandardTx, TransactionRoom.MostPostQuantumInputs);

        // A post-quantum input is the same size whoever spends beside it.
        var pq = W.GetPqAddress(0);
        Assert.Equal(TransactionRoom.InputBytes(pq), TransactionRoom.ForLegacyKey(compressed: false).InputBytesHere(pq));
        Assert.Equal(180, TransactionRoom.ForLegacyKey(compressed: false).InputBytesHere(address));
        Assert.Equal(148, TransactionRoom.ForLegacyKey(compressed: true).InputBytesHere(address));
        Assert.Equal(148, TransactionRoom.InputBytes(address));
    }

    [Fact]
    public void A_coin_is_let_in_only_when_the_whole_of_it_fits_and_is_counted_whole_once_in()
    {
        // 150 bytes over thirty uncompressed inputs: room for a 148-byte input, not for a 180-byte one.
        var address = Fixture.AddressOf(compressed: false);
        var room = new TransactionRoom(inputBudget: 30 * 180 + 150, legacyInputBytes: 180);
        var taken = 0;
        while (room.HasRoomFor(address)) { room.Take(address); taken++; }

        Assert.Equal(30, taken);
        Assert.Equal(30 * 180, room.Used);                                      // each counted at its own size, not the wallet key's
        Assert.False(room.HasRoomFor(address, pendingBytes: 0));
        Assert.True(new TransactionRoom(inputBudget: 180, legacyInputBytes: 180).HasRoomFor(address));
        Assert.False(new TransactionRoom(inputBudget: 180, legacyInputBytes: 180).HasRoomFor(address, pendingBytes: 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_signed_input_is_larger_than_the_room_counts_it(bool compressed)
    {
        using var key = Fixture.OldKey(compressed);
        var address = Fixture.AddressOf(compressed);
        var signed = LiteTransactionBuilder.BuildAndSign(LegacyInputs(address, 200), W.GetPqAddress(0),
            Fixture.Sum(0, 200), W.GetPqAddress(0), _ => key);
        var counted = TransactionRoom.ForLegacyKey(compressed).InputBytesHere(address);

        var tx = Transaction.Parse(signed.Hex, Net);
        Assert.All(tx.Inputs, input => Assert.InRange(input.ToBytes().Length, counted - 2, counted));
        // And with every input at the size counted, a full room is still a standard transaction.
        Assert.True(TransactionRoom.InputBudget + (tx.GetSerializedSize() - tx.Inputs.Sum(i => i.ToBytes().Length)) <= PqScript.MaxStandardTxBytes);
    }

    [Fact]
    public async Task Coins_still_being_checked_are_counted_at_the_size_of_the_room_they_are_for()
    {
        // Coins are looked at fifty at a time, and those not yet taken are counted as spoken for. Counted
        // at 148 bytes where each takes 180, a round let in more than the room holds.
        var rule = new ReadPathVerification(null, null, null, new VerifiedCoinLedger(new InMemoryWalletStateStore()), headerSync: null);
        var address = Fixture.AddressOf(compressed: false);
        var listed = Coins(40).Select(u => new LiteOwnedUtxo(address, u, Verified: false));
        var room = new TransactionRoom(inputBudget: 30 * 180, legacyInputBytes: 180);

        var pick = await rule.ProveSpendableAsync(listed, needSatoshis: null, int.MaxValue, CancellationToken.None, room);

        Assert.Equal(30, pick.Spendable.Count);                                 // 148 a coin would have let 36 in
        Assert.Equal(30 * 180, room.Used);
        Assert.Equal(Fixture.Sum(0, 10), pick.NoRoomSatoshis);
    }

    // ════════════════════════ the shipped personal-node wiring ════════════════════════

    /// <summary>The user's daemon on the wire: answers scantxoutset from a scripted coin list at
    /// <see cref="TipHeight"/>, records sendrawtransaction.</summary>
    private sealed class FakeNode : HttpMessageHandler
    {
        public long TipHeight = 4_400_000;                                     // past H_Q (4,250,000)
        public bool Dead;                                                      // nobody listening on the port
        public readonly Dictionary<string, List<(string TxId, int Vout, long Sats)>> Coins = new(StringComparer.Ordinal);
        public readonly List<string> Broadcast = [];
        public readonly List<string> Methods = [];

        public void Give(string address, int coins) =>
            Coins[address] = Enumerable.Range(0, coins).Select(i => (new string('d', 64), i, Fixture.ValueOf(i))).ToList();

        public void Confirm(Transaction tx)
        {
            var spent = tx.Inputs.Select(i => (i.PrevOut.Hash.ToString(), (int)i.PrevOut.N)).ToHashSet();
            foreach (var coins in Coins.Values) coins.RemoveAll(c => spent.Contains((c.TxId, c.Vout)));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Dead) throw new HttpRequestException("connection refused");
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var method = doc.RootElement.GetProperty("method").GetString()!;
            var args = doc.RootElement.GetProperty("params");
            lock (Methods) Methods.Add(method);
            switch (method)
            {
                case "scantxoutset":
                    var descriptor = args[1][0].GetString()!;                  // addr(X)
                    var rows = Coins.TryGetValue(descriptor[5..^1], out var list) ? list : [];
                    var unspents = string.Join(",", rows.Select(c =>
                        $$"""{"txid":"{{c.TxId}}","vout":{{c.Vout}},"amount":{{(c.Sats / 100_000_000m).ToString("0.00000000", CultureInfo.InvariantCulture)}},"height":{{TipHeight - 9}}}"""));
                    return Json($$"""{"result":{"success":true,"height":{{TipHeight}},"unspents":[{{unspents}}]},"error":null,"id":"lite"}""");
                case "sendrawtransaction":
                    var hex = args[0].GetString()!;
                    lock (Broadcast) Broadcast.Add(hex);
                    return Json($$"""{"result":"{{Transaction.Parse(hex, Net).GetHash()}}","error":null,"id":"lite"}""");
                default:
                    return Json("""{"result":null,"error":{"code":-32601,"message":"Method not found"},"id":"lite"}""");
            }
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>The head as shipped for a wallet set to its own node (<c>AddLiteWallet</c>, nothing by hand).</summary>
    private static ServiceProvider ShippedPersonalNodeHead(FakeNode node)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeedVault>(new MemoryVault());
        services.AddLiteWallet(new LiteWalletOptions
        {
            UsePersonalNode = true,
            PersonalNode = new PersonalNodeOptions("http://127.0.0.1:55413/", RpcUser: "u", RpcPassword: "p"),
            InnerHandlerFactory = () => node,
        });
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Through_the_shipped_personal_node_wiring_an_old_key_with_700_coins_reaches_a_new_wallet_in_two_sweeps()
    {
        // The report's set-up as shipped, and the case found beside it: the wallet has no coin of its own.
        var node = new FakeNode();
        node.Give(Fixture.AddressOf(compressed: true), 700);
        await using var head = ShippedPersonalNodeHead(node);
        Assert.IsType<PersonalNodeDataService>(head.GetRequiredService<IChainReader>());
        var svc = head.GetRequiredService<LiteWalletService>();
        Assert.True(await svc.UnlockAsync());
        var wif = Fixture.WifOf(compressed: true);
        long largest = Fixture.Sum(32, 668), rest = Fixture.Sum(0, 32);

        var check = await svc.CheckWifAsync(wif);
        Assert.Equal(largest, check.SpendableSatoshis);
        Assert.StartsWith("BQ", await svc.GetInternalDestinationAsync());       // was: a legacy B… address, the node at 4,400,000

        var first = await svc.SweepWifAsync(wif);

        Assert.True(first.Success, first.Error);                                // was: NotEnoughFundsException out of the service
        var tx1 = Transaction.Parse(Assert.Single(node.Broadcast), Net);
        AssertSweeps(tx1, 668, largest, postFork: true);

        node.Confirm(tx1);
        Assert.Equal(rest, (await svc.CheckWifAsync(wif)).SpendableSatoshis);
        var second = await svc.SweepWifAsync(wif);

        Assert.True(second.Success, second.Error);
        AssertSweeps(Transaction.Parse(node.Broadcast[1], Net), 32, rest, postFork: true);
    }

    // ════════════════════════ the tip, and so the kind of address ════════════════════════
    // The rule: the fork is active for the wallet once the highest tip it KNOWS of has reached the
    // activation height. What it knows: the checkpoint the app ships, the header chain it verified, and
    // on the user's own node, whose word is authoritative, a confirmed coin that node has listed (the
    // wallet's own or an old key's). A gateway's unproven figure is none of these (review of 2026-12-23).

    private static readonly long Shipped = HeaderChainSync.MainnetCheckpoint.Height;

    [Fact]
    public void The_checkpoint_the_app_ships_is_above_the_height_of_the_fork()
    {
        // The fact the mainnet wallet leans on: with it, nobody has to be asked whether the fork is active.
        Assert.True(Shipped >= BlazecoinChain.PqSigActivationHeight, $"checkpoint {Shipped:N0}, fork {BlazecoinChain.PqSigActivationHeight:N0}");
    }

    [Theory]
    [InlineData(false)]    // the node is there
    [InlineData(true)]     // the node is not there at all
    public async Task A_new_wallet_on_its_own_node_knows_the_fork_is_active_and_asks_the_node_nothing(bool dead)
    {
        var node = new FakeNode { Dead = dead };
        await using var head = ShippedPersonalNodeHead(node);
        var svc = head.GetRequiredService<LiteWalletService>();
        Assert.True(await svc.UnlockAsync());

        Assert.True(svc.PqActivated);                                           // before anything is read: was false, the wallet having no coin
        Assert.True(await svc.IsPqActivatedAsync());
        Assert.Equal(Shipped, svc.KnownTipHeight);
        Assert.StartsWith("BQ", await svc.GetInternalDestinationAsync());       // was: a legacy B… address
        Assert.Empty(node.Methods);                                             // no height asked for, no chainstate scanned: was a wait of up to a minute on a dead node
    }

    [Fact]
    public async Task On_the_shipped_wiring_a_new_wallets_sweep_pays_a_post_quantum_address()
    {
        var node = new FakeNode();
        await using var head = ShippedPersonalNodeHead(node);
        var svc = head.GetRequiredService<LiteWalletService>();
        Assert.True(await svc.UnlockAsync());
        node.Give(Fixture.AddressOf(compressed: true), 3);

        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed: true));

        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(node.Broadcast), Net), 3, Fixture.Sum(0, 3), postFork: true);
        Assert.DoesNotContain("getblockcount", node.Methods);
    }

    [Fact]
    public async Task A_wallet_on_a_gateway_knows_it_from_the_same_checkpoint_before_any_request_is_made()
    {
        var requests = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeedVault>(new MemoryVault());
        services.AddLiteWallet(new LiteWalletOptions
        {
            GatewayUrls = ["https://gw.test/"],
            InnerHandlerFactory = () => new Scripted(_ => { Interlocked.Increment(ref requests); return "[]"; }),
        });
        await using var gateway = services.BuildServiceProvider();
        var svc = gateway.GetRequiredService<LiteWalletService>();
        svc.LookAheadOnFirstRead = false;
        Assert.True(await svc.UnlockAsync());

        Assert.True(await svc.IsPqActivatedAsync());
        Assert.Equal(Shipped, svc.KnownTipHeight);
        Assert.Equal(0, requests);                                              // a fact the app ships: no gateway's word in it

        // And where the checkpoint does not reach the fork, a gateway is still not asked: its rows would say nothing.
        svc.PqActivationHeight = Shipped + 1;
        Assert.False(await svc.IsPqActivatedAsync());
        Assert.Equal(0, requests);                                              // was one read of every address, for "evidence"
    }

    [Theory]
    // A test chain: the fork at 1,000, and a checkpoint on either side of it.
    [InlineData(999L, false)]
    [InlineData(1000L, true)]       // the fork's own block
    [InlineData(1001L, true)]
    [InlineData(0L, false)]         // a chain that ships no checkpoint
    public async Task The_fork_is_active_from_the_activation_height_itself_by_the_checkpoint_the_app_ships(long checkpoint, bool active)
    {
        var reader = new PlainReader();
        var svc = new LiteWalletService(new MemoryVault(), reader, new CapturingRelay(), stateStore: new InMemoryWalletStateStore())
        { PqActivationHeight = 1000, ShippedCheckpointHeight = checkpoint };
        await svc.UnlockAsync();

        Assert.Equal(active, svc.PqActivated);
        Assert.Equal(active, await svc.IsPqActivatedAsync());
        Assert.Equal(checkpoint, svc.KnownTipHeight);
        Assert.Equal(Destination(active), await svc.GetInternalDestinationAsync());
        if (!active)
        {
            var (revealed, why) = await svc.RevealNextPqAddressAsync();         // no BQ… address is handed out before the fork
            Assert.False(revealed);
            Assert.Equal(svc.PqUnavailableReason, why);
        }
    }

    [Fact]
    public async Task Below_the_fork_a_coin_the_users_own_node_lists_still_shows_the_tip_has_passed_it()
    {
        var reader = new PlainReader();
        var svc = new LiteWalletService(new MemoryVault(), reader, new CapturingRelay(), stateStore: new InMemoryWalletStateStore())
        { PqActivationHeight = 1000, ShippedCheckpointHeight = 400 };
        await svc.UnlockAsync();
        Assert.False(await svc.IsPqActivatedAsync());

        reader.Utxos[W.GetReceiveAddress(0)] = Coins(1, height: 991);          // ten confirmations: the node's tip is 1,000

        Assert.True(await svc.IsPqActivatedAsync());
        Assert.Equal(1000, svc.KnownTipHeight);
    }

    [Fact]
    public async Task A_lower_height_never_takes_back_a_higher_tip_already_seen()
    {
        var reader = new PlainReader();
        var svc = new LiteWalletService(new MemoryVault(), reader, new CapturingRelay(), stateStore: new InMemoryWalletStateStore())
        { PqActivationHeight = 5000, ShippedCheckpointHeight = 50 };
        reader.Utxos[W.GetReceiveAddress(0)] = Coins(1, height: 2000);         // the wallet's own coin shows 2,009
        await svc.UnlockAsync();

        Assert.False(await svc.IsPqActivatedAsync());
        Assert.Equal(2009, svc.KnownTipHeight);

        reader.Utxos[W.GetReceiveAddress(0)] = Coins(1, height: 700);          // a later listing shows only 709
        Assert.False(await svc.IsPqActivatedAsync());
        reader.Utxos.Clear();                                                   // and then nothing at all
        Assert.False(await svc.IsPqActivatedAsync());

        Assert.Equal(2009, svc.KnownTipHeight);                                 // what was seen was seen
    }

    [Fact]
    public async Task With_no_fork_height_nothing_is_read_to_learn_the_tip()
    {
        var node = new FakeNode();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISeedVault>(new MemoryVault());
        services.AddLiteWallet(new LiteWalletOptions
        {
            UsePersonalNode = true,
            PersonalNode = new PersonalNodeOptions("http://127.0.0.1:55413/", RpcUser: "u", RpcPassword: "p"),
            InnerHandlerFactory = () => node,
        });
        await using var head = services.BuildServiceProvider();
        var svc = head.GetRequiredService<LiteWalletService>();
        svc.PqActivationHeight = null;
        await svc.UnlockAsync();

        Assert.False(await svc.IsPqActivatedAsync());
        Assert.Empty(node.Methods);
    }

    [Fact]
    public async Task A_gateways_unproven_heights_do_not_move_the_wallets_idea_of_the_tip()
    {
        // A gateway (the real verifier behind it) lists rows for the wallet and for an old key that claim a
        // height far past the fork. None is proven, and a proven coin's height is the header chain's to give.
        var reader = new Fixture.GatewayReader();
        var svc = new LiteWalletService(new MemoryVault(), reader, new CapturingRelay(), null, null, new LiteTxVerifier(reader),
            new InMemoryWalletStateStore(), null, null, new ChainCheckQueue { Pace = TimeSpan.Zero }, null)
        { PqActivationHeight = 9_000_000 };
        await svc.UnlockAsync();
        reader.Utxos[W.GetReceiveAddress(0)] = [new LiteChainUtxo(new string('a', 64), 0, 5_000, 10, 9_500_000, false)];
        reader.Utxos[Fixture.AddressOf(compressed: true)] = [new LiteChainUtxo(new string('b', 64), 0, 5_000, 10, 9_600_000, false)];

        await svc.GetBalanceBreakdownAsync();
        await svc.CheckWifAsync(Fixture.WifOf(compressed: true));

        Assert.Equal(0, svc.KnownTipHeight);                                    // was 9,600,009
        Assert.False(await svc.IsPqActivatedAsync());                           // was true: the gate opened on a gateway's say-so
        Assert.Equal(W.GetReceiveAddress(0), await svc.GetInternalDestinationAsync());
    }

    private sealed class Scripted(Func<string, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(answer(request.RequestUri!.AbsolutePath), Encoding.UTF8, "application/json") });
    }

    /// <summary>A wallet with no coin of its own, no header chain and no node to ask: the web wallet's shape.</summary>
    private static async Task<(LiteWalletService Svc, PlainReader Reader, CapturingRelay Relay)> NewWalletAsync(long activation)
    {
        var reader = new PlainReader();
        var relay = new CapturingRelay();
        var svc = new LiteWalletService(new MemoryVault(), reader, relay, stateStore: new InMemoryWalletStateStore())
        { PqActivationHeight = activation };
        await svc.UnlockAsync();
        return (svc, reader, relay);
    }

    [Theory]
    [InlineData(109, true)]     // the key's coins are at height 100 with ten confirmations: they show a tip of 109
    [InlineData(110, false)]
    public async Task For_a_wallet_with_no_coin_of_its_own_an_old_keys_coins_show_whether_the_fork_is_active(long activation, bool active)
    {
        var (svc, reader, relay) = await NewWalletAsync(activation);
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(3);
        Assert.False(await svc.IsPqActivatedAsync());                           // nothing read so far says so
        Assert.Equal(W.GetReceiveAddress(0), await svc.GetInternalDestinationAsync());

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed: true));

        Assert.Equal(Fixture.Sum(0, 3), check.SpendableSatoshis);
        Assert.Equal(109, svc.KnownTipHeight);                                  // was: 0, the key's coins counting for nothing
        Assert.Equal(active, svc.PqActivated);
        Assert.Equal(Destination(active), await svc.GetInternalDestinationAsync());

        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed: true));

        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), 3, Fixture.Sum(0, 3), active);
    }

    [Theory]
    [InlineData(109, true)]
    [InlineData(110, false)]
    public async Task A_sweep_with_no_check_before_it_pays_the_same_kind_of_address(long activation, bool active)
    {
        var (svc, reader, relay) = await NewWalletAsync(activation);
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(3);

        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed: true));   // the destination is chosen once the key's coins are read

        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), 3, Fixture.Sum(0, 3), active);
    }

    [Fact]
    public async Task Coins_that_are_not_confirmed_say_nothing_about_the_tip()
    {
        var (svc, reader, _) = await NewWalletAsync(activation: 100);
        reader.Utxos[Fixture.AddressOf(compressed: true)] =
            [new LiteChainUtxo(new string('d', 64), 0, 1_000_000, Confirmations: 0, BlockHeight: 5_000_000, false)];

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed: true));

        Assert.Equal(1_000_000, check.UnconfirmedSatoshis);
        Assert.Equal(0, svc.KnownTipHeight);
        Assert.False(svc.PqActivated);
    }

    [Fact]
    public async Task A_locked_wallet_refuses_a_sweep_before_any_chain_work()
    {
        var reader = new PlainReader();
        var svc = new LiteWalletService(new MemoryVault(), reader, new CapturingRelay());
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(3);

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.SweepWifAsync(Fixture.WifOf(compressed: true)));
        Assert.Equal(0, svc.KnownTipHeight);                                    // the key's coins were not even read
    }

    // ════════════════════════ a gateway: each coin proven, 400 a sweep ════════════════════════

    [Fact]
    public void The_block_of_many_coins_is_mined_with_its_pinned_nonce()
    {
        Assert.True(BlazecoinPoW.MeetsTarget(Fixture.Block.Header));
        Assert.True(Fixture.NonceIsPinned, $"The block changed: pin ManyCoinBlockFixture.PinnedNonce = {Fixture.Block.Header.Nonce}.");
    }

    [Theory]
    [InlineData(true, true, 700)]     // compressed key, BQ… destination
    [InlineData(false, true, 700)]    // uncompressed key: 400 of its inputs are about 72,000 bytes
    [InlineData(true, false, 401)]    // legacy destination, one coin over
    [InlineData(false, false, 401)]
    public async Task Through_a_gateway_the_key_is_swept_400_proven_coins_at_a_time(bool compressed, bool postFork, int coins)
    {
        var (svc, reader, relay) = await GatewayAsync(postFork);
        reader.List(compressed, coins);
        var wif = Fixture.WifOf(compressed);
        long largest = Fixture.Sum(coins - 400, 400), rest = Fixture.Sum(0, coins - 400);

        var check = await svc.CheckWifAsync(wif);

        Assert.Equal(largest, check.SpendableSatoshis);                         // the proof-work bound stays: 400 a sweep
        Assert.Equal(rest, check.BeyondOneSweepSatoshis);
        Assert.Equal(0, check.UnverifiedSatoshis);                              // was: the coins that wait, under "could not be verified"
        Assert.Null(check.UnverifiedReason);
        Assert.True(reader.RawCalls > 0 && reader.ProofCalls > 0);              // the real verifier really ran

        var first = await svc.SweepWifAsync(wif);

        Assert.True(first.Success, first.Error);
        var tx1 = Transaction.Parse(Assert.Single(relay.Sent), Net);
        AssertSweeps(tx1, 400, largest, postFork);

        Confirm(reader.Utxos, tx1);
        var again = await svc.CheckWifAsync(wif);
        Assert.Equal(rest, again.SpendableSatoshis);
        Assert.Equal(0, again.BeyondOneSweepSatoshis);
        var second = await svc.SweepWifAsync(wif);

        Assert.True(second.Success, second.Error);
        AssertSweeps(Transaction.Parse(relay.Sent[1], Net), coins - 400, rest, postFork);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Through_a_gateway_400_coins_go_in_one_sweep_with_nothing_left_waiting(bool compressed)
    {
        var (svc, reader, relay) = await GatewayAsync(postFork: true);
        reader.List(compressed, 400);

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed));
        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed));

        Assert.Equal(Fixture.Sum(0, 400), check.SpendableSatoshis);
        Assert.Equal(0, check.BeyondOneSweepSatoshis);
        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), 400, Fixture.Sum(0, 400), postFork: true);
    }

    [Fact]
    public async Task A_coin_a_gateway_made_up_is_still_the_only_thing_called_unverified()
    {
        var (svc, reader, relay) = await GatewayAsync(postFork: true);
        reader.List(compressed: true, 401);
        reader.Utxos[Fixture.AddressOf(compressed: true)].Add(
            new LiteChainUtxo(new string('f', 64), 0, 9_000_000, 25, Fixture.BlockHeight, false));   // the largest row, and not on any chain

        var check = await svc.CheckWifAsync(Fixture.WifOf(compressed: true));

        // The made-up row took one of the 400 places examined, so two real coins wait instead of one.
        Assert.Equal(402, check.UtxoCount);
        Assert.Equal(Fixture.Sum(2, 399), check.SpendableSatoshis);
        Assert.Equal(9_000_000, check.UnverifiedSatoshis);
        Assert.NotNull(check.UnverifiedReason);
        Assert.Equal(Fixture.Sum(0, 2), check.BeyondOneSweepSatoshis);

        var sweep = await svc.SweepWifAsync(Fixture.WifOf(compressed: true));

        Assert.True(sweep.Success, sweep.Error);
        AssertSweeps(Transaction.Parse(Assert.Single(relay.Sent), Net), 399, Fixture.Sum(2, 399), postFork: true);
    }

    // ════════════════════════ too big for the legacy builder ════════════════════════

    private static List<LiteUtxo> LegacyInputs(string address, int count) =>
        Enumerable.Range(0, count).Select(i => new LiteUtxo(new string('d', 64), i, Fixture.ValueOf(i), address)).ToList();

    [Fact]
    public void The_legacy_builder_refuses_a_transaction_too_big_to_be_standard_in_the_wallets_own_words()
    {
        using var key = Fixture.OldKey(compressed: true);
        var address = Fixture.AddressOf(compressed: true);
        var inputs = LegacyInputs(address, 700);

        // was: NBitcoin.NotEnoughFundsException, which no caller catches
        var refused = Assert.Throws<InvalidOperationException>(() => LiteTransactionBuilder.BuildAndSign(
            inputs, W.GetReceiveAddress(0), inputs.Sum(u => u.Satoshis), W.GetReceiveAddress(0), _ => key));

        Assert.Contains("100,000-byte standard limit", refused.Message);
        Assert.Contains("move the coins in several transactions", refused.Message);
    }

    [Fact]
    public async Task The_send_pipeline_reports_a_transaction_too_big_for_the_legacy_builder_as_an_ordinary_refusal()
    {
        using var key = Fixture.OldKey(compressed: true);
        var relay = new CapturingRelay();
        var pipeline = new LiteSendPipeline(relay, null, null, verifier: null);

        var result = await pipeline.ExecuteAsync(W.GetReceiveAddress(0), LegacyInputs(Fixture.AddressOf(compressed: true), 700),
            amountSatoshis: null, W.GetReceiveAddress(0), _ => key, CancellationToken.None);   // was: the exception escaped

        Assert.False(result.Success);
        Assert.Null(result.TxId);
        Assert.Contains("100,000-byte standard limit", result.Error);
        Assert.Empty(relay.Sent);
        Assert.Empty(pipeline.SessionSentTxIds);
    }

    [Theory]
    [InlineData(true, 668, 684)]
    [InlineData(false, 548, 566)]
    public void Around_the_limit_the_legacy_builder_either_builds_a_standard_transaction_or_refuses_plainly(bool compressed, int from, int to)
    {
        using var key = Fixture.OldKey(compressed);
        var address = Fixture.AddressOf(compressed);
        var refusedFrom = -1;
        for (var n = from; n <= to; n++)
        {
            var inputs = LegacyInputs(address, n);
            try
            {
                var signed = LiteTransactionBuilder.BuildAndSign(inputs, W.GetReceiveAddress(0), inputs.Sum(u => u.Satoshis), W.GetReceiveAddress(0), _ => key);
                Assert.True(refusedFrom < 0, $"{n} coins were built after {refusedFrom} were refused");
                Assert.True(Transaction.Parse(signed.Hex, Net).GetSerializedSize() <= PqScript.MaxStandardTxBytes);
            }
            catch (InvalidOperationException refused)
            {
                Assert.Contains("100,000-byte standard limit", refused.Message);
                if (refusedFrom < 0) refusedFrom = n;
            }
        }
        Assert.True(refusedFrom > Most(compressed), $"refused from {refusedFrom} coins");   // the room the wallet picks to is inside the builder's limit
    }

    // ════════════════════════ the refusal names the coins the wallet holds ════════════════════════

    [Fact]
    public async Task Too_many_legacy_coins_for_one_transaction_are_refused_in_words_about_legacy_coins()
    {
        var (svc, reader, relay) = await OwnNodeAsync(postFork: false);
        reader.Utxos[W.GetReceiveAddress(0)] = Coins(700, tag: 'e');            // the wallet's own coins, all legacy

        var refused = await svc.SendAsync(Fixture.AddressOf(compressed: true), Fixture.Sum(0, 700) - 10_000);

        Assert.False(refused.Success);
        Assert.Contains("more coins than one transaction can carry", refused.Error);
        Assert.Contains("at most 668 legacy coins", refused.Error);
        Assert.DoesNotContain("post-quantum", refused.Error);                   // was: "(at most 26 post-quantum coins)"
        Assert.Empty(relay.Sent);
    }

    /// <summary>The wallet's first BQ… address, revealed, holding <paramref name="count"/> coins of 0.02 BLZ.</summary>
    private static async Task<(LiteWalletService Svc, PlainReader Reader, CapturingRelay Relay)> WithPostQuantumCoinsAsync(int count)
    {
        var reader = new PlainReader();
        var relay = new CapturingRelay();
        var state = new InMemoryWalletStateStore();
        await state.SetPqAddressCountAsync(1);
        var pq0 = W.GetPqKey(0);
        reader.Utxos[pq0.Address()] = Enumerable.Range(0, count)
            .Select(i => new LiteChainUtxo(new string('c', 64), i, 2_000_000, 10, 100, false, Encoders.Hex.EncodeData(pq0.ScriptPubKey))).ToList();
        var svc = new LiteWalletService(new MemoryVault(), reader, relay, stateStore: state) { PqActivationHeight = 100 };
        await svc.UnlockAsync();
        return (svc, reader, relay);
    }

    [Fact]
    public async Task Too_many_post_quantum_coins_are_refused_in_words_about_post_quantum_coins()
    {
        var (svc, _, relay) = await WithPostQuantumCoinsAsync(30);

        var refused = await svc.SendAsync(W.GetReceiveAddress(5), 27 * 2_000_000);

        Assert.False(refused.Success);
        Assert.Contains("(at most 26 post-quantum coins)", refused.Error);
        Assert.DoesNotContain("legacy", refused.Error);
        Assert.Empty(relay.Sent);
    }

    [Fact]
    public async Task A_wallet_with_both_kinds_is_told_the_limit_of_each()
    {
        var (svc, reader, relay) = await WithPostQuantumCoinsAsync(26);
        reader.Utxos[W.GetReceiveAddress(0)] = Coins(10, tag: 'e');             // smaller legacy coins: four fit beside the 26

        var refused = await svc.SendAsync(Fixture.AddressOf(compressed: true), 26 * 2_000_000 + Fixture.Sum(0, 10) - 10_000);

        Assert.False(refused.Success);
        Assert.Contains("(at most 26 post-quantum coins or 668 legacy coins, and fewer of each when both are spent together)", refused.Error);
        Assert.Empty(relay.Sent);
    }
}

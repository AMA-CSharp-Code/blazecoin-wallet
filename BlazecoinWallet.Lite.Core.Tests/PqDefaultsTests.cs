using BlazecoinWallet.Lite.Data;
using BlazecoinWallet.Lite.Pq;
using NBitcoin;
using NBitcoin.DataEncoders;

namespace BlazecoinWallet.Lite.Core.Tests;

/// <summary>
/// Post-quantum BY DEFAULT in the lite wallets (web + Android), 2026-09-28 — the lite twin of desktop
/// 2.0.9. Before it, change was legacy-only (every spend of a BQ… coin put its change back on ECDSA),
/// a legacy-key sweep landed on the legacy receive address, and there was no one-step move to BQ….
/// Pins: before the fork nothing changes (legacy change on the BIP44 change chain, which advances);
/// after it change goes to the wallet's BQ… address WITHOUT advancing (or gapping) the legacy change
/// chain; the WIF sweep and the move land on BQ…; the move spends only legacy coins, in one send with
/// one output, capped per run; and a restore still finds everything (the PQ chain is gap-scanned).
/// </summary>
public class PqDefaultsTests
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";

    private static readonly Network Net = BlazecoinNetwork.Instance;

    private sealed class MemoryVault : ISeedVault
    {
        public string? Stored = TestMnemonic;
        public Task<bool> HasWalletAsync() => Task.FromResult(Stored != null);
        public Task SaveMnemonicAsync(string m) { Stored = m; return Task.CompletedTask; }
        public Task<string?> LoadMnemonicAsync() => Task.FromResult(Stored);
        public Task ClearAsync() { Stored = null; return Task.CompletedTask; }
    }

    /// <summary>Per-address coins; every listed address counts as used. Coins sit at height 100 with 10
    /// confirmations, so the implied tip is 109 — tests choose the activation height around it.</summary>
    private sealed class AddressReader : IChainReader
    {
        public readonly Dictionary<string, List<LiteChainUtxo>> Utxos = new(StringComparer.Ordinal);
        public readonly HashSet<string> Used = new(StringComparer.Ordinal);
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => false;
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default)
            => Task.FromResult(Used.Contains(a) || Utxos.ContainsKey(a) ? new LiteAddressSummary(0, 0, 0, 1) : null);
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteChainUtxo>>(Utxos.TryGetValue(a, out var l) ? l : []);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    private sealed class CapturingRelay : ITxRelay
    {
        public readonly List<string> Sent = [];
        public LiteBroadcastResult? Next;
        public Task<LiteBroadcastResult> BroadcastAsync(string hex, CancellationToken ct = default)
        {
            Sent.Add(hex);
            return Task.FromResult(Next ?? LiteBroadcastResult.Ok(Transaction.Parse(hex, Net).GetHash().ToString()));
        }
    }

    private static LiteChainUtxo Coin(char tag, int vout, long sats, string? scriptHex = null)
        => new(new string(tag, 64), vout, sats, 10, 100, false, scriptHex);

    private static string Hex(byte[] b) => Encoders.Hex.EncodeData(b);

    private static readonly LiteHdWallet W = LiteHdWallet.Restore(TestMnemonic);

    /// <param name="activation">100 = the fork is active at the implied tip (109); null = no height yet.</param>
    private static (LiteWalletService svc, AddressReader reader, CapturingRelay relay, InMemoryWalletStateStore state) Build(long? activation)
    {
        var reader = new AddressReader();
        var relay = new CapturingRelay();
        var state = new InMemoryWalletStateStore();
        var svc = new LiteWalletService(new MemoryVault(), reader, relay, stateStore: state) { PqActivationHeight = activation };
        return (svc, reader, relay, state);
    }

    // ════════════════════════════════════════════════════════════ change

    [Fact]
    public async Task Before_the_fork_change_stays_on_the_legacy_change_chain_and_advances_it()
    {
        var (svc, reader, relay, state) = Build(activation: null);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 100_000_000)];
        await svc.UnlockAsync();

        var r = await svc.SendAsync(W.GetReceiveAddress(5), 30_000_000);

        Assert.True(r.Success, r.Error);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Contains(tx.Outputs, o => o.ScriptPubKey == new BitcoinPubKeyAddress(W.GetChangeAddress(0), Net).ScriptPubKey && o.Value.Satoshi == 70_000_000);
        Assert.Equal(1, await state.GetChangeAddressCountAsync());
        Assert.Equal(0, svc.PqRevealedCount);
    }

    [Fact]
    public async Task After_the_fork_change_goes_to_BQ_and_the_legacy_change_chain_is_untouched()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 100_000_000)];
        await svc.UnlockAsync();

        var r = await svc.SendAsync(W.GetReceiveAddress(5), 30_000_000);

        Assert.True(r.Success, r.Error);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(new BitcoinPubKeyAddress(W.GetReceiveAddress(5), Net).ScriptPubKey, tx.Outputs[0].ScriptPubKey);
        Assert.Equal(W.GetPqKey(0).ScriptPubKey, tx.Outputs[1].ScriptPubKey.ToBytes());
        Assert.Equal(70_000_000, tx.Outputs[1].Value.Satoshi);
        Assert.Equal(0, await state.GetChangeAddressCountAsync());   // no gap in the legacy chain
        Assert.Equal(1, svc.PqRevealedCount);                        // first BQ address revealed for it
        Assert.Equal(1, await state.GetPqAddressCountAsync());
    }

    [Fact]
    public async Task Post_quantum_change_reuses_the_newest_revealed_BQ_address()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await state.SetPqAddressCountAsync(3);                       // three BQ addresses revealed earlier
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 100_000_000)];
        await svc.UnlockAsync();

        Assert.True((await svc.SendAsync(W.GetReceiveAddress(5), 10_000_000)).Success);

        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(W.GetPqKey(2).ScriptPubKey, tx.Outputs[1].ScriptPubKey.ToBytes());
        Assert.Equal(3, svc.PqRevealedCount);                        // nothing new revealed
    }

    [Fact]
    public async Task Spending_a_BQ_coin_returns_its_change_to_BQ()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        var pq0 = W.GetPqKey(0);
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[pq0.Address()] = [Coin('b', 0, 80_000_000, Hex(pq0.ScriptPubKey))];
        await svc.UnlockAsync();

        var r = await svc.SendAsync(W.GetReceiveAddress(5), 20_000_000);

        Assert.True(r.Success, r.Error);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(PqInputVerdict.OK, PqInputVerifier.Verify(tx, 0, 80_000_000, pq0.ScriptPubKey, activated: true));
        Assert.Equal(pq0.ScriptPubKey, tx.Outputs[1].ScriptPubKey.ToBytes());   // the 09-28 mainnet case, fixed
        Assert.Equal(60_000_000, tx.Outputs[1].Value.Satoshi);
    }

    [Fact]
    public async Task Send_max_has_no_change_either_side_of_the_fork()
    {
        foreach (var activation in new long?[] { null, 100 })
        {
            var (svc, reader, relay, state) = Build(activation);
            reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 100_000_000)];
            await svc.UnlockAsync();
            Assert.True((await svc.SendMaxAsync(W.GetReceiveAddress(5))).Success);
            Assert.Single(Transaction.Parse(Assert.Single(relay.Sent), Net).Outputs);
            Assert.Equal(0, await state.GetChangeAddressCountAsync());
        }
    }

    [Fact]
    public async Task A_restore_finds_coins_left_on_the_BQ_change_address()
    {
        var (svc, reader, _, state) = Build(activation: 100);
        reader.Used.Add(W.GetPqAddress(0));                          // change landed there before the restore
        reader.Utxos[W.GetPqAddress(0)] = [Coin('c', 1, 70_000_000, Hex(W.GetPqKey(0).ScriptPubKey))];

        await svc.RestoreWalletAsync(TestMnemonic);

        Assert.Equal(1, svc.PqRevealedCount);
        Assert.Equal(70_000_000, await svc.GetSpendableAsync());
    }

    [Fact]
    public async Task A_wallet_with_only_BQ_coins_learns_the_tip_from_them_without_header_sync()
    {
        // 2026-09-28: the tip used to come from LEGACY coins only, so a wallet that had moved
        // everything to BQ… (and had no header sync) never opened the gate and showed zero.
        var (svc, reader, _, state) = Build(activation: 100);
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[W.GetPqAddress(0)] = [Coin('b', 0, 60_000_000, Hex(W.GetPqKey(0).ScriptPubKey))];
        await svc.UnlockAsync();

        Assert.Equal(60_000_000, await svc.GetSpendableAsync());
        Assert.True(svc.PqActivated);
        Assert.Equal(109, svc.KnownTipHeight);
    }

    [Fact]
    public async Task BQ_coins_read_for_the_tip_are_still_not_owned_below_the_fork_height()
    {
        var (svc, reader, _, state) = Build(activation: 5_000_000);     // tip 109 is far below it
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 10_000_000)];
        reader.Utxos[W.GetPqAddress(0)] = [Coin('b', 0, 60_000_000, Hex(W.GetPqKey(0).ScriptPubKey))];
        await svc.UnlockAsync();

        Assert.Equal(10_000_000, await svc.GetSpendableAsync());       // the BQ coin can't be spent yet
        Assert.False(svc.PqActivated);
        Assert.Equal(0, (await svc.MoveLegacyToPostQuantumAsync()).MovedCoins);
    }

    // ════════════════════════════════════════════════════════════ internal destination + WIF sweep

    [Fact]
    public async Task The_internal_destination_is_legacy_before_the_fork_and_BQ_after_it()
    {
        var (before, r1, _, _) = Build(activation: null);
        r1.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 1_000_000)];
        await before.UnlockAsync();
        Assert.Equal(before.Address, await before.GetInternalDestinationAsync());
        Assert.Equal(0, before.PqRevealedCount);

        var (after, r2, _, _) = Build(activation: 100);
        r2.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 1_000_000)];
        await after.UnlockAsync();
        Assert.Equal(W.GetPqAddress(0), await after.GetInternalDestinationAsync());
        Assert.Equal(W.GetPqAddress(0), await after.GetInternalDestinationAsync());   // stable, no second reveal
        Assert.Equal(1, after.PqRevealedCount);
    }

    [Fact]
    public async Task A_legacy_key_sweep_lands_on_BQ_after_the_fork()
    {
        var (svc, reader, relay, _) = Build(activation: 100);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 1_000_000)];   // gives the wallet its tip
        using var old = new Key();
        var oldAddress = old.GetAddress(ScriptPubKeyType.Legacy, Net).ToString();
        reader.Utxos[oldAddress] = [Coin('d', 0, 25_000_000), Coin('d', 1, 5_000_000)];
        await svc.UnlockAsync();

        var r = await svc.SweepWifAsync(old.GetWif(Net).ToString());

        Assert.True(r.Success, r.Error);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        var output = Assert.Single(tx.Outputs);
        Assert.Equal(W.GetPqKey(0).ScriptPubKey, output.ScriptPubKey.ToBytes());
        Assert.Equal(30_000_000, output.Value.Satoshi);
    }

    [Fact]
    public async Task A_legacy_key_sweep_before_the_fork_lands_on_the_legacy_receive_address()
    {
        var (svc, reader, relay, _) = Build(activation: null);
        using var old = new Key();
        reader.Utxos[old.GetAddress(ScriptPubKeyType.Legacy, Net).ToString()] = [Coin('d', 0, 25_000_000)];
        await svc.UnlockAsync();

        Assert.True((await svc.SweepWifAsync(old.GetWif(Net).ToString())).Success);

        var output = Assert.Single(Transaction.Parse(Assert.Single(relay.Sent), Net).Outputs);
        Assert.Equal(new BitcoinPubKeyAddress(svc.Address, Net).ScriptPubKey, output.ScriptPubKey);
    }

    // ════════════════════════════════════════════════════════════ move everything to post-quantum

    [Fact]
    public async Task The_breakdown_says_how_much_is_still_legacy()
    {
        var (svc, reader, _, state) = Build(activation: 100);
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 40_000_000)];
        reader.Utxos[W.GetPqAddress(0)] = [Coin('b', 0, 60_000_000, Hex(W.GetPqKey(0).ScriptPubKey))];
        await svc.UnlockAsync();

        var b = await svc.GetBalanceBreakdownAsync();

        Assert.Equal(100_000_000, b.Spendable);
        Assert.Equal(40_000_000, b.SpendableLegacy);
    }

    [Fact]
    public async Task Moving_is_refused_before_the_fork_and_sends_nothing()
    {
        var (svc, reader, relay, _) = Build(activation: null);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 40_000_000)];
        await svc.UnlockAsync();

        var r = await svc.MoveLegacyToPostQuantumAsync();

        Assert.False(r.Success);
        Assert.Contains("hasn't been set", r.Error);
        Assert.Equal(1, r.RemainingLegacyCoins);
        Assert.Empty(relay.Sent);
    }

    [Fact]
    public async Task Moving_sends_every_legacy_coin_in_one_output_to_BQ_and_leaves_BQ_coins_alone()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await state.SetPqAddressCountAsync(1);
        await state.SetChangeAddressCountAsync(1);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 40_000_000), Coin('a', 1, 10_000_000)];
        reader.Utxos[W.GetChangeAddress(0)] = [Coin('e', 0, 5_000_000)];                               // legacy change counts
        reader.Utxos[W.GetPqAddress(0)] = [Coin('b', 0, 60_000_000, Hex(W.GetPqKey(0).ScriptPubKey))]; // already safe
        await svc.UnlockAsync();

        var r = await svc.MoveLegacyToPostQuantumAsync();

        Assert.True(r.Success, r.Error);
        Assert.Equal(3, r.MovedCoins);
        Assert.Equal(55_000_000, r.MovedSatoshis);
        Assert.Equal(0, r.RemainingLegacyCoins);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(3, tx.Inputs.Count);
        Assert.DoesNotContain(tx.Inputs, i => i.PrevOut.Hash == uint256.Parse(new string('b', 64)));
        var output = Assert.Single(tx.Outputs);                      // one output, no change
        Assert.Equal(W.GetPqKey(0).ScriptPubKey, output.ScriptPubKey.ToBytes());
        Assert.Equal(55_000_000, output.Value.Satoshi);              // zero fee
        Assert.Equal(r.TxId, tx.GetHash().ToString());

        // The moved coins are held out of reads until the gateway catches up, so a second press finds nothing.
        Assert.Equal(0, (await svc.GetBalanceBreakdownAsync()).SpendableLegacy);
        var again = await svc.MoveLegacyToPostQuantumAsync();
        Assert.False(again.Success);
        Assert.Contains("no legacy coins", again.Error);
        Assert.Single(relay.Sent);
    }

    [Fact]
    public async Task A_wallet_with_nothing_legacy_is_told_so()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[W.GetPqAddress(0)] = [Coin('b', 0, 60_000_000, Hex(W.GetPqKey(0).ScriptPubKey))];
        await svc.UnlockAsync();

        var r = await svc.MoveLegacyToPostQuantumAsync();

        Assert.False(r.Success);
        Assert.Contains("already on a post-quantum address", r.Error);
        Assert.Empty(relay.Sent);
    }

    [Fact]
    public async Task A_move_takes_at_most_MaxInputsPerMove_coins_largest_first_and_reports_the_rest()
    {
        var (svc, reader, relay, _) = Build(activation: 100);
        var coins = Enumerable.Range(0, LiteWalletService.MaxInputsPerMove + 1).Select(i => Coin('f', i, 1_000_000 + i)).ToList();
        reader.Utxos[W.GetReceiveAddress(0)] = coins;
        await svc.UnlockAsync();

        var r = await svc.MoveLegacyToPostQuantumAsync();

        Assert.True(r.Success, r.Error);
        Assert.Equal(LiteWalletService.MaxInputsPerMove, r.MovedCoins);
        Assert.Equal(1, r.RemainingLegacyCoins);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.DoesNotContain(tx.Inputs, i => i.PrevOut.N == 0);    // the smallest coin waits for the next run
        Assert.True(tx.GetSerializedSize() <= PqScript.MaxStandardTxBytes);
    }

    [Fact]
    public async Task A_rejected_move_reports_the_reason_and_nothing_is_held_back()
    {
        var (svc, reader, relay, _) = Build(activation: 100);
        reader.Utxos[W.GetReceiveAddress(0)] = [Coin('a', 0, 40_000_000)];
        relay.Next = LiteBroadcastResult.Fail("txn-mempool-conflict", BroadcastFailureKind.Rejected);
        await svc.UnlockAsync();

        var r = await svc.MoveLegacyToPostQuantumAsync();

        Assert.False(r.Success);
        Assert.Contains("txn-mempool-conflict", r.Error);
        Assert.Equal(1, r.RemainingLegacyCoins);
        Assert.Equal(40_000_000, (await svc.GetBalanceBreakdownAsync()).SpendableLegacy);   // not marked spent
    }

    // ════════════════════════════════════════════════ more coins than one transaction carries
    // Bug-bounty report 2026-11-30: coins were picked with no thought for the 26 post-quantum
    // inputs a standard transaction can carry, so the builder refused the pick. A wallet with 27
    // or more BQ… coins could never Send Max; an amount that needed the 27th coin failed too.

    /// <summary><paramref name="count"/> BQ… coins on the wallet's first post-quantum address, worth 1, 2, 3… million satoshis.</summary>
    private static async Task<PqKey> GivePqCoinsAsync(AddressReader reader, InMemoryWalletStateStore state, int count, Func<int, long>? satoshis = null)
    {
        var pq0 = W.GetPqKey(0);
        await state.SetPqAddressCountAsync(1);
        reader.Utxos[pq0.Address()] = Enumerable.Range(0, count)
            .Select(i => Coin('c', i, satoshis?.Invoke(i) ?? (i + 1) * 1_000_000L, Hex(pq0.ScriptPubKey))).ToList();
        return pq0;
    }

    [Fact]
    public async Task Send_max_with_more_BQ_coins_than_fit_sends_the_largest_26_and_the_rest_next_time()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await GivePqCoinsAsync(reader, state, count: 30);
        await svc.UnlockAsync();
        long largest26 = Enumerable.Range(5, 26).Sum(i => i * 1_000_000L);         // 5..30 million
        long smallest4 = 1_000_000L + 2_000_000L + 3_000_000L + 4_000_000L;

        var max = await svc.GetMaxSendAsync();
        Assert.Equal(new LiteMaxSend(largest26, smallest4), max);                   // what the review shows before anything is signed
        Assert.Equal(largest26 + smallest4, await svc.GetSpendableAsync());

        var first = await svc.SendMaxAsync(W.GetReceiveAddress(5), reviewedSatoshis: max.Sendable);

        Assert.True(first.Success, first.Error);                                    // was: "A transaction can carry at most 26 post-quantum inputs"
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(PqScript.MaxPqInputsPerStandardTx, tx.Inputs.Count);
        Assert.Equal(largest26, Assert.Single(tx.Outputs).Value.Satoshi);
        Assert.True(tx.GetSerializedSize() <= PqScript.MaxStandardTxBytes);
        Assert.DoesNotContain(tx.Inputs, i => i.PrevOut.N < 4);                     // the four smallest wait

        var second = await svc.SendMaxAsync(W.GetReceiveAddress(5));                // the same button again takes the rest

        Assert.True(second.Success, second.Error);
        var rest = Transaction.Parse(relay.Sent[1], Net);
        Assert.Equal(4, rest.Inputs.Count);
        Assert.Equal(smallest4, Assert.Single(rest.Outputs).Value.Satoshi);
    }

    [Fact]
    public async Task An_amount_that_needs_a_27th_BQ_coin_is_refused_with_the_most_one_transaction_can_send()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await GivePqCoinsAsync(reader, state, count: 30, satoshis: _ => 1_000_000L);
        await svc.UnlockAsync();

        var tooMany = await svc.SendAsync(W.GetReceiveAddress(5), 27_000_000);

        Assert.False(tooMany.Success);
        Assert.Contains("more coins than one transaction can carry", tooMany.Error);
        Assert.Contains("0.26", tooMany.Error);                                     // the most that can go: 26 coins
        Assert.DoesNotContain("Insufficient", tooMany.Error);                       // the money is there
        Assert.Empty(relay.Sent);

        var fits = await svc.SendAsync(W.GetReceiveAddress(5), 26_000_000);

        Assert.True(fits.Success, fits.Error);
        Assert.Equal(26, Transaction.Parse(Assert.Single(relay.Sent), Net).Inputs.Count);
    }

    [Fact]
    public async Task Legacy_coins_share_the_room_and_the_transaction_stays_standard()
    {
        var (svc, reader, relay, state) = Build(activation: 100);
        await GivePqCoinsAsync(reader, state, count: 26, satoshis: _ => 2_000_000L);
        reader.Utxos[W.GetReceiveAddress(0)] = Enumerable.Range(0, 10).Select(i => Coin('d', i, 1_000_000)).ToList();
        await svc.UnlockAsync();

        var max = await svc.GetMaxSendAsync();
        var r = await svc.SendMaxAsync(W.GetReceiveAddress(5), reviewedSatoshis: max.Sendable);

        Assert.True(r.Success, r.Error);
        var tx = Transaction.Parse(Assert.Single(relay.Sent), Net);
        Assert.Equal(26 + 4, tx.Inputs.Count);                                      // 26 x 3,782 bytes leave room for four legacy inputs
        Assert.True(tx.GetSerializedSize() <= PqScript.MaxStandardTxBytes);
        Assert.Equal(new LiteMaxSend(52_000_000 + 4_000_000, 6_000_000), max);
    }

    [Fact]
    public void The_room_in_one_transaction_is_26_post_quantum_inputs_or_668_legacy_ones()
    {
        var pq = W.GetPqKey(0).Address();
        var legacy = W.GetReceiveAddress(0);

        Assert.Equal(new LiteMaxSend(26, 1), LiteTxSize.Fit(Enumerable.Repeat((pq, 1L), 27)));
        Assert.Equal(new LiteMaxSend(668, 32), LiteTxSize.Fit(Enumerable.Repeat((legacy, 1L), 700)));   // the desktop's size for a legacy input: one model for both wallets
        Assert.Equal(new LiteMaxSend(3, 0), LiteTxSize.Fit([(pq, 1L), (legacy, 1L), (pq, 1L)]));   // an ordinary wallet: everything goes
        Assert.True(26 * TransactionRoom.InputBytes(pq) <= TransactionRoom.InputBudget);
        Assert.True(27 * TransactionRoom.InputBytes(pq) > TransactionRoom.InputBudget);
        Assert.Equal(BlazecoinWallet.Core.Services.TransactionSizes.LegacyInput, TransactionRoom.InputBytes(legacy));
        var room = new TransactionRoom(); room.Take(pq); Assert.Equal(TransactionRoom.InputBytes(pq), room.Used);
        Assert.False(room.HasRoomFor(pq, pendingBytes: TransactionRoom.InputBudget));   // room spoken for by coins still being checked counts
    }
}

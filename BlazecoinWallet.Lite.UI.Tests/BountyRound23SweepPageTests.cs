using AngleSharp.Dom;
using BlazecoinWallet.Lite;
using BlazecoinWallet.Lite.Data;
using BlazecoinWallet.Lite.Pq;
using BlazecoinWallet.Lite.UI.Pages;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;
using NBitcoin.DataEncoders;
using Fixture = BlazecoinWallet.Lite.Tests.ManyCoinBlockFixture;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>
/// Bug-bounty report 2026-12-23 as the user meets it on "Recover an Old Wallet": a key with 700 coins.
/// With the user's own node the page offered all 700 as "Recoverable now" and "Sweep It All In" then
/// failed every time ("The transaction would be 102,947 bytes…"); for a wallet with no coin of its own
/// the sweep went to a legacy address, or threw out of the page. Now the page offers what one sweep
/// carries, says what waits for the next, and a second pass moves the rest.
/// </summary>
public class BountyRound23SweepPageTests : LiteUiTestBase
{
    private const long ForkActiveHeight = 4_400_000;          // past the production H_Q (4,250,000)
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);   // a sweep signs hundreds of inputs
    private static readonly Network Net = BlazecoinNetwork.Instance;
    private static readonly LiteHdWallet W = LiteHdWallet.Restore(TestMnemonic);
    private static readonly long Hq = BlazecoinChain.PqSigActivationHeight!.Value;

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

    /// <summary>The old key's first <paramref name="count"/> coins, mined at <paramref name="height"/> with ten
    /// confirmations (so the tip they show is <paramref name="height"/> + 9).</summary>
    private static List<LiteChainUtxo> Coins(int count, long height) =>
        Enumerable.Range(0, count).Select(i => new LiteChainUtxo(new string('d', 64), i, Fixture.ValueOf(i), 10, height, false)).ToList();

    private static string Blz(long satoshis) => LiteUnits.Format(satoshis, LiteUnit.Blz);

    private static IElement Button(IRenderedComponent<Sweep> cut, string label) =>
        cut.FindAll("button").Single(b => b.TextContent.Contains(label));

    private static void CheckKey(IRenderedComponent<Sweep> cut, bool compressed)
    {
        cut.Find("input").Change(Fixture.WifOf(compressed));
        Button(cut, "Check Key").Click();
        cut.WaitForAssertion(() => Assert.Contains(Fixture.AddressOf(compressed), cut.Markup), Patience);
    }

    private static void SweepItAllIn(IRenderedComponent<Sweep> cut, FakeRelay relay, int broadcasts)
    {
        Button(cut, "Sweep It All In").Click();
        cut.WaitForAssertion(() => Assert.Contains("Recovered!", cut.Markup), Patience);
        Assert.Empty(cut.FindAll(".lite-error"));
        Assert.Equal(broadcasts, relay.Calls);
        Assert.Contains(relay.SentTxId, cut.Markup);
    }

    /// <summary>The transaction is standard, has one output, and that output pays the wallet's address of the
    /// expected kind exactly <paramref name="satoshis"/>.</summary>
    private static Transaction AssertSweeps(FakeRelay relay, int coins, long satoshis, bool postQuantum)
    {
        var tx = Transaction.Parse(relay.LastHex!, Net);
        Assert.Equal(coins, tx.Inputs.Count);
        Assert.True(tx.GetSerializedSize() <= PqScript.MaxStandardTxBytes, $"{tx.GetSerializedSize():N0} bytes");
        var output = Assert.Single(tx.Outputs);
        Assert.Equal(satoshis, output.Value.Satoshi);
        var destination = postQuantum ? W.GetPqAddress(0) : W.GetReceiveAddress(0);
        Assert.Equal(Encoders.Hex.EncodeData(LiteTxVerifier.ScriptForAddress(destination)!), output.ScriptPubKey.ToHex());
        return tx;
    }

    /// <summary>The chain moves on: what the transaction spent is no longer listed.</summary>
    private static void Confirm(Dictionary<string, List<LiteChainUtxo>> listed, Transaction tx)
    {
        var spent = tx.Inputs.Select(i => (i.PrevOut.Hash.ToString(), (int)i.PrevOut.N)).ToHashSet();
        foreach (var coins in listed.Values) coins.RemoveAll(u => spent.Contains((u.TxId, u.OutputIndex)));
    }

    private static void AssertOffers(IRenderedComponent<Sweep> cut, long recoverable, long waiting, bool postQuantum)
    {
        Assert.Contains("Recoverable now", cut.Find(".lite-address").TextContent);
        Assert.Contains(Blz(recoverable), cut.Find(".lite-balance").TextContent);
        if (waiting > 0)
        {
            Assert.Contains($"+ {Blz(waiting)}", cut.Markup);
            Assert.Contains("more is listed for this key and has not been checked yet", cut.Markup);   // listed, not proven: it says so
            Assert.Contains("more coins than one sweep can carry — sweep these, then check the key again", cut.Markup);
        }
        else Assert.DoesNotContain("one sweep can carry", cut.Markup);
        Assert.DoesNotContain("could not be", cut.Markup);                       // nothing here failed a check
        Assert.DoesNotContain("listed by the gateway", cut.Markup);
        Assert.Equal(postQuantum, cut.Markup.Contains("(post-quantum address)"));
        Assert.Contains(postQuantum ? W.GetPqAddress(0) : W.GetReceiveAddress(0), cut.Markup);
    }

    // ════════════════════════ the user's own node ════════════════════════

    [Theory]
    [InlineData(true, true, 668)]     // the report: a compressed key, the fork active
    [InlineData(true, false, 668)]    // legacy destination
    [InlineData(false, true, 550)]    // an uncompressed key: larger inputs, fewer fit
    [InlineData(false, false, 550)]
    public void On_ones_own_node_a_key_with_700_coins_is_recovered_in_two_sweeps(bool compressed, bool forkActive, int most)
    {
        var height = forkActive ? ForkActiveHeight : 100;
        var reader = new PlainReader();
        reader.Utxos[Fixture.AddressOf(compressed)] = Coins(700, height);
        reader.Utxos[W.GetReceiveAddress(0)] = [new LiteChainUtxo(new string('a', 64), 0, 5_000, 10, height, false)];   // the wallet's own coin
        var relay = new FakeRelay();
        Wire(new LoadedVault(), reader, relay);
        long largest = Fixture.Sum(700 - most, most), rest = Fixture.Sum(0, 700 - most);
        var cut = RenderComponent<Sweep>();

        CheckKey(cut, compressed);

        AssertOffers(cut, largest, rest, forkActive);                            // was: all 700 as "Recoverable now", no note

        SweepItAllIn(cut, relay, broadcasts: 1);                                 // was: "The transaction would be 102,947 bytes…"
        var first = AssertSweeps(relay, most, largest, forkActive);

        Confirm(reader.Utxos, first);
        CheckKey(cut, compressed);                                               // the key again, as the page asked

        AssertOffers(cut, rest, waiting: 0, forkActive);

        SweepItAllIn(cut, relay, broadcasts: 2);
        AssertSweeps(relay, 700 - most, rest, forkActive);
    }

    [Fact]
    public void A_key_whose_coins_fit_one_sweep_is_offered_whole_with_no_note()
    {
        var reader = new PlainReader();
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(668, ForkActiveHeight);
        reader.Utxos[W.GetReceiveAddress(0)] = [new LiteChainUtxo(new string('a', 64), 0, 5_000, 10, ForkActiveHeight, false)];
        var relay = new FakeRelay();
        Wire(new LoadedVault(), reader, relay);
        var cut = RenderComponent<Sweep>();

        CheckKey(cut, compressed: true);

        AssertOffers(cut, Fixture.Sum(0, 668), waiting: 0, postQuantum: true);
        SweepItAllIn(cut, relay, broadcasts: 1);
        AssertSweeps(relay, 668, Fixture.Sum(0, 668), postQuantum: true);
    }

    // ════════════════════════ a wallet with no coin of its own ════════════════════════

    [Theory]
    [InlineData(0, true)]      // the key's newest coin shows the tip at the fork's height
    [InlineData(-1, false)]    // one block short
    public void A_new_wallet_is_shown_and_paid_the_address_the_keys_coins_call_for(long tipPastActivation, bool forkActive)
    {
        var reader = new PlainReader();
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(3, Hq + tipPastActivation - 9);
        var relay = new FakeRelay();
        Wire(new LoadedVault(), reader, relay);
        var cut = RenderComponent<Sweep>();

        CheckKey(cut, compressed: true);

        AssertOffers(cut, Fixture.Sum(0, 3), waiting: 0, forkActive);            // was: a legacy address, whatever the height
        SweepItAllIn(cut, relay, broadcasts: 1);
        AssertSweeps(relay, 3, Fixture.Sum(0, 3), forkActive);                   // and the sweep pays the address that was shown
    }

    [Fact]
    public void A_new_wallet_recovers_a_key_with_700_coins_without_an_error_out_of_the_page()
    {
        var reader = new PlainReader();
        reader.Utxos[Fixture.AddressOf(compressed: true)] = Coins(700, ForkActiveHeight);
        var relay = new FakeRelay();
        Wire(new LoadedVault(), reader, relay);
        var cut = RenderComponent<Sweep>();

        CheckKey(cut, compressed: true);
        AssertOffers(cut, Fixture.Sum(32, 668), Fixture.Sum(0, 32), postQuantum: true);

        SweepItAllIn(cut, relay, broadcasts: 1);                                 // was: NotEnoughFundsException, caught by nothing

        AssertSweeps(relay, 668, Fixture.Sum(32, 668), postQuantum: true);
        Assert.False(Renderer.UnhandledException.IsCompleted);
    }

    // ════════════════════════ a gateway: each coin proven ════════════════════════

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Through_a_gateway_the_page_offers_400_proven_coins_and_says_what_is_listed_beyond_them(bool compressed)
    {
        var reader = new Fixture.GatewayReader();
        reader.List(compressed, 700);
        var relay = new FakeRelay();
        Wire(new LoadedVault(), reader, relay);
        // As a head has it: the fork is known active from the checkpoint the app ships. (This used to
        // lean on the gateway's unproven rows saying how high the chain is: review of 2026-12-23.)
        Services.AddSingleton(new LiteWalletService(new LoadedVault(), reader, relay, verifier: new LiteTxVerifier(reader))
        { ShippedCheckpointHeight = HeaderChainSync.MainnetCheckpoint.Height });
        long largest = Fixture.Sum(300, 400), rest = Fixture.Sum(0, 300);
        var cut = RenderComponent<Sweep>();

        CheckKey(cut, compressed);

        // The 300 that wait were not failed by any check: their own line, not "could not be verified".
        AssertOffers(cut, largest, rest, postQuantum: true);
        Assert.True(reader.ProofCalls > 0);                                      // the real verifier ran

        SweepItAllIn(cut, relay, broadcasts: 1);
        var first = AssertSweeps(relay, 400, largest, postQuantum: true);

        Confirm(reader.Utxos, first);
        CheckKey(cut, compressed);
        AssertOffers(cut, rest, waiting: 0, postQuantum: true);
        SweepItAllIn(cut, relay, broadcasts: 2);
        AssertSweeps(relay, 300, rest, postQuantum: true);
    }
}

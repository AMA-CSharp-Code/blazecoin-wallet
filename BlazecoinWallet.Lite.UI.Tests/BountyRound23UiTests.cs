using System.Text.RegularExpressions;
using BlazecoinWallet.Lite.Data;
using BlazecoinWallet.Lite.UI.Pages;
using BlazecoinWallet.Lite.UI.Shared;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>
/// Bug-bounty reports 2026-12-23 as the user meets them: the words of the "Received" toast the
/// real layout renders for what the real watcher raises, and what the Home and Send pages say
/// when the wallet's coins could not be read.
/// </summary>
public class BountyRound23UiTests : LiteUiTestBase
{
    // ════════════════════════ the toast ════════════════════════

    private sealed class ScriptedSource : IWalletUtxoSource
    {
        public bool IsUnlocked => true;
        public int WalletSession => 0;
        public bool ReadingForUser => false;
        public IReadOnlyCollection<string> SessionSentTxIds => [];
        public Func<LiteCoinRead> Next = () => new LiteCoinRead([], Complete: true) { ReadAddresses = ["Baddress"] };
        public Task<LiteCoinRead> ReadAllUtxosAsync(CancellationToken ct = default) => Task.FromResult(Next());

        public void Lists(params LiteOwnedUtxo[] rows) => Next = () => new LiteCoinRead(rows, Complete: true) { ReadAddresses = ["Baddress"] };
        public void Fails() => Next = () => new LiteCoinRead([], Complete: false);
    }

    private static readonly string T = new('1', 64);

    private static LiteOwnedUtxo Row(int vout, long sats, int confs, bool verified, string? txId = null) =>
        new("Baddress", new LiteChainUtxo(txId ?? T, vout, sats, confs, confs > 0 ? 100 : 0, false), verified);

    /// <summary>The layout STARTS the watcher when it renders, and that first poll is the baseline
    /// when it reads the whole wallet: whatever the source serves then "was already there".</summary>
    private (IRenderedComponent<LiteLayout> Cut, IncomingPaymentWatcher Watcher, ScriptedSource Source) RenderLayout(
        Action<ScriptedSource>? atStart = null)
    {
        Wire(new LoadedVault(), new FakeReader { SpendableSats = 0 }, new FakeRelay());
        var source = new ScriptedSource();
        atStart?.Invoke(source);
        var watcher = new IncomingPaymentWatcher(source);
        Services.AddSingleton(watcher);
        return (RenderComponent<LiteLayout>(), watcher, source);
    }

    private static string[] ToastTexts(IRenderedComponent<LiteLayout> cut) =>
        cut.FindAll(".lite-toast > span").Select(s => Regex.Replace(s.TextContent, @"\s+", " ").Trim()).ToArray();

    [Theory]
    [InlineData(true)]     // the genuine row listed first
    [InlineData(false)]    // the made-up row listed first
    public async Task The_toast_for_a_proven_coin_says_the_coin_whatever_made_up_row_shares_its_transaction(bool genuineFirst)
    {
        var (cut, watcher, source) = RenderLayout();
        try
        {
            await watcher.PollOnceAsync();
            var genuine = Row(0, 546, confs: 1, verified: true);
            var madeUp = Row(1, 50_000_000_000, confs: 0, verified: false);
            source.Lists(genuineFirst ? [genuine, madeUp] : [madeUp, genuine]);
            await watcher.PollOnceAsync();
            await watcher.PollOnceAsync();

            // Was "▼ Received 500.00000546 BLZ · 1 conf", or "▽ Incoming 500.00000546 BLZ · unconfirmed"
            // with the made-up row first.
            cut.WaitForAssertion(() => Assert.Equal(["▼ Received 0.00000546 BLZ · 1 conf"], ToastTexts(cut)));
            Assert.DoesNotContain("lite-toast-pending", cut.Find(".lite-toast").ClassName);
        }
        finally { watcher.Stop(); }
    }

    [Fact]
    public async Task A_made_up_unconfirmed_row_alone_is_still_only_ever_incoming_unconfirmed()
    {
        var (cut, watcher, source) = RenderLayout();
        try
        {
            await watcher.PollOnceAsync();
            source.Lists(Row(0, 50_000_000_000, confs: 0, verified: false));
            await watcher.PollOnceAsync();

            cut.WaitForAssertion(() => Assert.Equal(["▽ Incoming 500 BLZ · unconfirmed"], ToastTexts(cut)));
            Assert.Contains("lite-toast-pending", cut.Find(".lite-toast").ClassName);   // never the confident style
        }
        finally { watcher.Stop(); }
    }

    [Theory]
    [InlineData(false)]    // the gateway answers "no coins" for one poll
    [InlineData(true)]     // the read fails for one poll
    public async Task One_bad_poll_does_not_toast_an_old_coin_as_received(bool readFails)
    {
        var old = Row(0, 250_000_000, confs: 120, verified: true);
        var (cut, watcher, source) = RenderLayout(s => s.Lists(old));    // baseline: the old coin
        try
        {
            await watcher.PollOnceAsync();
            if (readFails) source.Fails(); else source.Lists();
            await watcher.PollOnceAsync();                               // the bad poll
            source.Lists(old);
            await watcher.PollOnceAsync();
            // Something real, so the assertion below waits on a toast that does come.
            source.Lists(old, Row(0, 100_000_000, confs: 1, verified: true, txId: new string('2', 64)));
            await watcher.PollOnceAsync();

            // Was "▼ Received 2.5 BLZ · 120 conf" first.
            cut.WaitForAssertion(() => Assert.Equal(["▼ Received 1 BLZ · 1 conf"], ToastTexts(cut)));
        }
        finally { watcher.Stop(); }
    }

    /// <summary>The start-up shape: the session's FIRST read fails, the second is whole.</summary>
    [Fact]
    public async Task A_failed_first_read_does_not_toast_every_coin_in_the_wallet()
    {
        var (cut, watcher, source) = RenderLayout(s => s.Fails());       // the layout's own first poll: failed
        try
        {
            LiteOwnedUtxo[] wallet =
            [
                Row(0, 250_000_000, confs: 120, verified: true),
                Row(0, 1_000_000_000, confs: 4000, verified: true, txId: new string('2', 64)),
                Row(0, 700_000_000, confs: 90_000, verified: true, txId: new string('3', 64)),
            ];
            await watcher.PollOnceAsync();                               // still failing
            source.Lists(wallet);
            await watcher.PollOnceAsync();                               // the first whole read: the baseline
            source.Lists([.. wallet, Row(0, 100_000_000, confs: 1, verified: true, txId: new string('4', 64))]);
            await watcher.PollOnceAsync();

            // Was three toasts: "Received 2.5 BLZ · 120 conf", "10 BLZ · 4000 conf", "7 BLZ · 90000 conf".
            cut.WaitForAssertion(() => Assert.Equal(["▼ Received 1 BLZ · 1 conf"], ToastTexts(cut)));
        }
        finally { watcher.Stop(); }
    }

    // ════════════════════════ a read that failed, on the pages ════════════════════════

    /// <summary>The wallet's coin listings, with a switch that makes the read fail.</summary>
    private sealed class FlakyLookup(IChainReader reader) : IUtxoLookup
    {
        public bool Failing;
        public async Task<UtxoLookup> LookUpUtxosAsync(string address, CancellationToken ct = default) =>
            Failing ? UtxoLookup.NotAnswered : new(true, await reader.GetUtxosAsync(address, ct));
    }

    /// <summary>The test base's wiring, with the wallet service handed the lookup as every head's is.</summary>
    private FlakyLookup WireWithLookup(FakeReader reader, FakeRelay relay)
    {
        var vault = new LoadedVault();
        Wire(vault, reader, relay);
        var lookup = new FlakyLookup(reader);
        var wallet = new LiteWalletService(vault, reader, relay, utxoLookup: lookup);
        wallet.MarkBackupVerifiedAsync().GetAwaiter().GetResult();
        Services.AddSingleton(wallet);                                   // the last registration is the one resolved
        return lookup;
    }

    [Fact]
    public void Home_says_when_the_coins_could_not_be_read_and_stops_saying_it_when_they_can()
    {
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, new FakeRelay());
        lookup.Failing = true;
        var cut = RenderComponent<Home>();

        // Was a plain "0 BLZ", with nothing to tell it from an empty wallet.
        cut.WaitForAssertion(() => Assert.Contains("could not be read just now", cut.Find(".lite-read-incomplete").TextContent));
        Assert.Contains("may be short", cut.Find(".lite-read-incomplete").TextContent);

        lookup.Failing = false;
        cut.FindAll("button").First(b => b.TextContent.Contains("Refresh")).Click();

        cut.WaitForAssertion(() => Assert.Contains("0.12345678", cut.Find(".lite-balance").TextContent));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
    }

    [Fact]
    public void Home_does_not_call_coins_it_could_not_read_an_unconfirmed_send()
    {
        // The address summary answered (0.5 BLZ) and the coin listing did not. The gap between
        // them used to be explained as "leaving in an unconfirmed send".
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 50_000_000 }, new FakeRelay());
        lookup.Failing = true;
        var cut = RenderComponent<Home>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".lite-read-incomplete")));
        Assert.DoesNotContain("leaving in an unconfirmed send", cut.Markup);
    }

    [Fact]
    public void Home_still_names_an_in_flight_send_when_the_coins_were_read()
    {
        WireWithLookup(new FakeReader { SpendableSats = 0, SummaryBalance = 10_000_000 }, new FakeRelay());
        var cut = RenderComponent<Home>();

        cut.WaitForAssertion(() => Assert.Contains("leaving in an unconfirmed send", cut.Markup));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
    }

    [Fact]
    public void Home_does_not_say_it_of_a_wallet_that_is_simply_empty()
    {
        WireWithLookup(new FakeReader { SpendableSats = 0 }, new FakeRelay());
        var cut = RenderComponent<Home>();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".lite-balance")));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
    }

    [Fact]
    public void A_send_while_the_coins_cannot_be_read_says_so_and_not_that_the_balance_is_short()
    {
        var relay = new FakeRelay();
        var lookup = WireWithLookup(new FakeReader(), relay);
        var cut = RenderComponent<Send>();
        cut.Find("input[placeholder='B…']").Change("Bf3VWe6aNDbXkQcqju3kSGCYBVymTtin29");
        cut.Find("input[inputmode='decimal']").Input("0.05");
        cut.FindAll("button").First(b => b.TextContent.Contains("Review")).Click();

        lookup.Failing = true;                                           // the gateway stops answering
        cut.FindAll("button").First(b => b.TextContent.Contains("Confirm")).Click();

        cut.WaitForAssertion(() => Assert.Contains("could not all be read", cut.Find(".lite-error").TextContent));
        Assert.DoesNotContain("Insufficient", cut.Markup);               // was "Insufficient spendable balance: 0 BLZ available"
        Assert.Equal(0, relay.Calls);
    }
}

using BlazecoinWallet.Lite.Data;
using BlazecoinWallet.Lite.UI.Pages;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace BlazecoinWallet.Lite.UI.Tests;

/// <summary>
/// The review of 2026-12-23 as the user meets it: the pages that still made a false statement of a
/// read that failed — the old-key Sweep page ("Recoverable now 0 … holds no spendable coins"), the
/// Send page ("spendable: 0", and Send Max on part of the wallet) and the Provenance page ("No
/// confirmed coins to trace yet").
/// </summary>
public class BountyRound23ReviewUiTests : LiteUiTestBase
{
    /// <summary>A reader's coin listings, with a switch that makes every read fail, and a count.</summary>
    private sealed class FlakyLookup(IChainReader reader) : IUtxoLookup
    {
        public bool Failing;
        /// <summary>This many of the next reads fail, then they answer.</summary>
        public int FailNext;
        /// <summary>An address that cannot be read while the others can.</summary>
        public string? FailingFor;
        public int Asked;
        public async Task<UtxoLookup> LookUpUtxosAsync(string address, CancellationToken ct = default)
        {
            Asked++;
            if (FailNext > 0) { FailNext--; return UtxoLookup.NotAnswered; }
            return Failing || address == FailingFor ? UtxoLookup.NotAnswered : new(true, await reader.GetUtxosAsync(address, ct));
        }
    }

    /// <summary>The test base's wiring, with the wallet service handed the lookup as every head's is.</summary>
    private FlakyLookup WireWithLookup(IChainReader reader, FakeRelay relay)
    {
        var vault = new LoadedVault();
        Wire(vault, reader, relay);
        var lookup = new FlakyLookup(reader);
        var wallet = new LiteWalletService(vault, reader, relay, utxoLookup: lookup);
        wallet.MarkBackupVerifiedAsync().GetAwaiter().GetResult();
        Services.AddSingleton(wallet);                                   // the last registration is the one resolved
        return lookup;
    }

    private static AngleSharp.Dom.IElement Button(IRenderedFragment cut, string label) =>
        cut.FindAll("button").First(b => b.TextContent.Contains(label));

    // ════════════════════════ the old-key Sweep page ════════════════════════

    [Fact]
    public void The_sweep_page_says_a_keys_coins_could_not_be_read_and_shows_no_figures_for_it()
    {
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, new FakeRelay());
        var cut = RenderComponent<Sweep>();
        var wif = new NBitcoin.Key().GetWif(BlazecoinWallet.Lite.BlazecoinNetwork.Instance).ToString();
        cut.Find("input").Change(wif);

        lookup.Failing = true;                                           // every gateway failing, or the own node down
        Button(cut, "Check Key").Click();

        cut.WaitForAssertion(() => Assert.Contains("coins could not be read just now", cut.Find(".lite-error").TextContent));
        Assert.DoesNotContain("Recoverable now", cut.Markup);            // was "Recoverable now 0"
        Assert.DoesNotContain("holds no spendable coins", cut.Markup);   // was "This key holds no spendable coins right now."
        Assert.DoesNotContain("Sweep It All In", cut.Markup);

        lookup.Failing = false;                                          // the same press, once it can be read
        Button(cut, "Check Key").Click();

        cut.WaitForAssertion(() => Assert.Contains("Recoverable now", cut.Markup));
        Assert.Contains("0.12345678", cut.Find(".lite-balance").TextContent);
        Assert.Empty(cut.FindAll(".lite-error"));
    }

    // ════════════════════════ the Send page ════════════════════════

    [Fact]
    public void The_send_page_says_when_its_spendable_figure_is_from_part_of_the_wallet()
    {
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, new FakeRelay());
        lookup.Failing = true;
        var cut = RenderComponent<Send>();

        // Was a plain "spendable: 0".
        cut.WaitForAssertion(() => Assert.Contains("could not be read just now", cut.Find(".lite-read-incomplete").TextContent));
        Assert.Contains("spendable: 0", cut.Markup);

        // Send Max is not engaged on it: only a whole read is "everything". The press reads again.
        Button(cut, "Send Max").Click();
        Assert.DoesNotContain("Sending Max", cut.Markup);
        Assert.Equal("", cut.Find("input[inputmode='decimal']").GetAttribute("value") ?? "");

        lookup.Failing = false;
        Button(cut, "Send Max").Click();                                 // and this time it is whole

        cut.WaitForAssertion(() => Assert.Contains("✓ Sending Max", cut.Markup));
        Assert.Equal("0.12345678", cut.Find("input[inputmode='decimal']").GetAttribute("value"));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
        Assert.Contains("spendable: 0.12345678", cut.Markup);
    }

    [Fact]
    public void Pressing_send_max_goes_back_for_the_coins_that_could_not_be_read()
    {
        // Second review of 2026-12-23: the press made one more ordinary read and gave up on it. It now
        // goes back for the addresses that were missed, so a read that fails once does not cost a press.
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, new FakeRelay());
        lookup.FailNext = 2;                                             // the page's own read, and the press's first try
        var cut = RenderComponent<Send>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".lite-read-incomplete")));

        Button(cut, "Send Max").Click();

        cut.WaitForAssertion(() => Assert.Contains("✓ Sending Max", cut.Markup));   // was still refused after this press
        Assert.Equal("0.12345678", cut.Find("input[inputmode='decimal']").GetAttribute("value"));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
        Assert.Equal(3, lookup.Asked);                                   // only the address that was missed was asked again
    }

    [Fact]
    public void The_send_page_reads_the_wallets_coins_once_for_both_of_its_figures()
    {
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, new FakeRelay());
        var cut = RenderComponent<Send>();

        cut.WaitForAssertion(() => Assert.Contains("spendable: 0.12345678", cut.Markup));
        Assert.Empty(cut.FindAll(".lite-read-incomplete"));
        Assert.Equal(1, lookup.Asked);                                   // one address, one read: it was two

        Button(cut, "Send Max").Click();                                 // a whole read is already in hand: no third
        Assert.Contains("✓ Sending Max", cut.Markup);
        Assert.Equal(1, lookup.Asked);
    }

    [Fact]
    public void A_send_max_confirmed_while_an_address_cannot_be_read_says_the_read_failed()
    {
        var relay = new FakeRelay();
        var lookup = WireWithLookup(new FakeReader { SpendableSats = 12_345_678 }, relay);
        var cut = RenderComponent<Send>();
        cut.WaitForAssertion(() => Assert.Contains("spendable: 0.12345678", cut.Markup));
        cut.Find("input[placeholder='B…']").Change("Bf3VWe6aNDbXkQcqju3kSGCYBVymTtin29");
        Button(cut, "Send Max").Click();
        Button(cut, "Review").Click();

        lookup.Failing = true;                                           // the gateway stops answering before Confirm
        Button(cut, "Confirm").Click();

        cut.WaitForAssertion(() => Assert.Contains("could not all be read", cut.Find(".lite-error").TextContent));
        Assert.DoesNotContain("balance changed", cut.Markup);            // was "Your spendable balance changed … is now 0 BLZ"
        Assert.Equal(0, relay.Calls);
    }

    // ════════════════════════ the Provenance page ════════════════════════

    private sealed class AncestryReader : IChainReader, IAncestryReader
    {
        public int Traces;
        /// <summary>True: a trace answers with a small catalogue; false: it fails ("not scripted").</summary>
        public bool Traced;
        public bool SupportsHistory => true;
        public bool SupportsChainVerification => false;
        public Task<LiteAddressSummary?> GetAddressAsync(string a, CancellationToken ct = default)
            => Task.FromResult<LiteAddressSummary?>(new LiteAddressSummary(10_000_000, 10_000_000, 0, 1));
        public Task<IReadOnlyList<LiteChainUtxo>> GetUtxosAsync(string a, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteChainUtxo>>([new LiteChainUtxo(new string('a', 64), 0, 10_000_000, 10, 100, false)]);
        public Task<IReadOnlyList<LiteHistoryEntry>> GetHistoryAsync(string a, int p = 1, int ps = 25, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LiteHistoryEntry>>([]);
        public Task<string?> GetRawTransactionHexAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetTxOutProofAsync(string txId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<LiteAncestryResult> GetAncestryAsync(string address, CancellationToken ct = default)
        {
            Traces++;
            if (!Traced) return Task.FromResult(LiteAncestryResult.Fail("not scripted"));
            var minted = new DateTime(2014, 5, 23, 0, 0, 0, DateTimeKind.Utc);
            var model = new LiteVintageModel(10_000_000,
                [new LiteVintageRow("2014", "2014", "Year", 10_000_000, 1, 413, minted, minted)],
                [new LiteVintageRow("2014-05", "May 2014", "Year", 10_000_000, 1, 413, minted, minted)], []);
            return Task.FromResult(LiteAncestryResult.Ok(new LiteAncestryReport(address, 10_000_000, 1, 3, model, model, false, null)));
        }
    }

    [Fact]
    public void The_provenance_page_does_not_call_coins_it_could_not_read_an_empty_wallet()
    {
        var reader = new AncestryReader();
        var lookup = WireWithLookup(reader, new FakeRelay());
        var page = RenderComponent<Provenance>();
        page.WaitForAssertion(() => Assert.Contains("Trace provenance", page.Markup));

        lookup.Failing = true;
        page.Find("button.lite-btn").Click();

        page.WaitForAssertion(() => Assert.Contains("could not be read just now", page.Find(".lite-error").TextContent));
        Assert.DoesNotContain("No confirmed coins to trace yet", page.Markup);   // was exactly that
        Assert.Equal(0, reader.Traces);

        lookup.Failing = false;
        page.Find("button.lite-btn").Click();
        page.WaitForAssertion(() => Assert.Equal(1, reader.Traces));     // a whole read goes on to the trace
    }

    [Fact]
    public async Task The_provenance_page_traces_the_coins_it_could_read_and_says_the_catalogue_is_of_part_of_the_wallet()
    {
        // Second review of 2026-12-23: it refused whenever one address could not be read, which a wallet
        // of many addresses meets all the time. What was read is traced, under a line that says so.
        var reader = new AncestryReader { Traced = true };
        var lookup = WireWithLookup(reader, new FakeRelay());
        var wallet = Services.GetRequiredService<LiteWalletService>();
        Assert.True(await wallet.UnlockAsync());
        Assert.True((await wallet.RevealNextAddressAsync()).Ok);         // two addresses
        var page = RenderComponent<Provenance>();
        page.WaitForAssertion(() => Assert.Contains("Trace provenance", page.Markup));

        lookup.FailingFor = wallet.Address;                              // the newer one cannot be read
        page.Find("button.lite-btn").Click();

        page.WaitForAssertion(() => Assert.Contains("covers only part of your wallet", page.Find(".lite-read-incomplete").TextContent));
        Assert.Equal(1, reader.Traces);                                  // was 0: refused outright
        Assert.Empty(page.FindAll(".lite-error"));
        Assert.Contains("2014", page.Markup);                            // the catalogue of what was read is shown

        lookup.FailingFor = null;
        page.Find("button.lite-btn").Click();
        page.WaitForAssertion(() => Assert.Equal(3, reader.Traces));     // both addresses this time
        Assert.Empty(page.FindAll(".lite-read-incomplete"));
    }
}

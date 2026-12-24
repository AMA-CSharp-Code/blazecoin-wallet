using BlazecoinWallet.Core.Services;
using BlazecoinWallet.Core.Services.Mining;
using BlazecoinWallet.Core.Services.Receive;
using BlazecoinWallet.Core.Services.Wallets;
using BlazecoinWallet.Maui;
using Bunit;
using NSubstitute;
using static BlazecoinWallet.Desktop.Tests.ReceivePageExtensions;

namespace BlazecoinWallet.Desktop.Tests;

/// <summary>
/// Bug-bounty round twenty-three (2026-12-23), the Receive page. The saved receive-address list
/// belonged to no wallet: after the active wallet changed — by the user's choice, or by itself when
/// the active wallet was unloaded or removed — the page went on offering the previous wallet's
/// addresses with a working QR code and Copy button, named no wallet, sent label edits for those
/// addresses to the wallet that was now active, and kept the addresses of a wallet that had been
/// deleted from disk.
/// <para>These tests render the real page over the real services (see <see cref="ReceiveWorld"/>)
/// and assert what reaches the screen, the clipboard, the node and the saved list.</para>
/// </summary>
public class BountyRound23ReceiveListTests
{
    // ---- the list is the active wallet's, and the page says whose it is ----

    [Fact]
    public async Task After_a_switch_by_the_user_only_the_new_wallets_addresses_are_shown_and_the_page_names_it()
    {
        using var w = new ReceiveWorld(active: "Primary", savingsLoaded: false);
        var savingsOwn = w.Savings.Mint("savings-main");            // made outside the GUI, labelled in the wallet

        var page = w.OpenReceive();
        Assert.Equal("Primary", page.WalletNamed());
        page.Generate(rowsAfter: 1);
        var primaryAddr = page.Rows()[0];
        Assert.Contains(primaryAddr, w.Primary.Keys);

        await w.Manager.ActivateAsync("Savings");                   // Dashboard → Load another
        page = w.OpenReceive();

        Assert.Equal("Savings", page.WalletNamed());
        Assert.Equal(new[] { savingsOwn }, page.Rows());            // was: Primary's address, and Savings' own not offered
        Assert.DoesNotContain(primaryAddr, page.Markup);

        // QR and Copy exist for the active wallet's address only, and hand out that address.
        page.Find("button.qr-btn").Click();
        Assert.Equal(savingsOwn, page.Find(".qr-panel .qr-addr").TextContent.Trim());
        Assert.Equal(new[] { savingsOwn }, Copied(() => page.Find("td.addr-actions button:not(.qr-btn)").Click()));
        Assert.Equal(new[] { savingsOwn }, Copied(() => page.Find(".qr-panel button.qr-copy").Click()));

        await w.Manager.ActivateAsync("Primary");                   // and back: nothing was lost
        page = w.OpenReceive();
        Assert.Equal("Primary", page.WalletNamed());
        Assert.Equal(new[] { primaryAddr }, page.Rows());
        Assert.DoesNotContain(savingsOwn, page.Markup);
    }

    [Fact]
    public async Task After_the_app_switched_by_itself_nothing_of_the_old_wallet_is_shown_before_the_notice_is_acknowledged()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];
        var primaryOwn = w.Primary.Mint("primary-main");

        // The active wallet is unloaded: the window moves to Primary and raises the notice.
        Assert.Equal(WalletOpResult.ActiveReassigned, await w.Manager.UnloadAsync("Savings"));
        Assert.Equal("Primary", w.Wallets.Active);
        Assert.NotNull(w.Notice.Current);

        page = w.OpenReceive();

        Assert.NotNull(w.Notice.Current);                           // still not acknowledged
        Assert.Equal("Primary", page.WalletNamed());
        Assert.DoesNotContain(savingsAddr, page.Markup);            // was: listed, with QR and Copy working
        Assert.Equal(new[] { primaryOwn }, page.Rows());
        Assert.Equal(new[] { primaryOwn }, Copied(() => page.Find("td.addr-actions button:not(.qr-btn)").Click()));

        // Writes are still held until the notice is acknowledged: no new address, no label, nothing on the wire.
        page.GenerateButton().Click();
        page.WaitForAssertion(() => Assert.Contains("has not been confirmed yet, so nothing was done", page.Find(".alert-danger").TextContent));
        page.FindAll("table.addr-table tbody tr input.label-input")[0].Change("x");
        page.WaitForAssertion(() => Assert.Contains("Couldn't save label", page.Find(".alert-danger").TextContent));
        Assert.Single(w.Node.Of("getnewaddress"));                  // the one made on Savings before the switch
        Assert.Empty(w.Node.Of("setlabel"));
        Assert.Equal(new[] { primaryOwn }, page.Rows());
    }

    [Fact]
    public void A_page_that_is_open_drops_the_old_wallets_rows_and_QR_code_when_the_active_wallet_changes()
    {
        // A balance read elsewhere in the window can move the app to another wallet while Receive is on screen.
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];
        page.Find("button.qr-btn").Click();
        Assert.Equal(savingsAddr, page.Find(".qr-panel .qr-addr").TextContent.Trim());

        w.Notice.Record("Savings", "Primary");
        w.Wallets.SetActive("Primary");

        page.WaitForAssertion(() => Assert.Equal("Primary", page.WalletNamed()), TimeSpan.FromSeconds(10));
        ReceiveWorld.Settle(page);
        Assert.DoesNotContain(savingsAddr, page.Markup);
        Assert.Empty(page.FindAll(".qr-panel"));
        Assert.Empty(page.Rows());
    }

    [Fact]
    public async Task While_the_new_wallet_is_still_being_checked_the_old_wallets_rows_are_already_off_the_screen()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];
        page.Find("button.qr-btn").Click();
        var nodeAnswers = new TaskCompletionSource();
        w.Line.Hold = (_, wallet) => wallet == "Primary" || wallet == "" ? nodeAnswers.Task : null;

        w.Wallets.SetActive("Primary");                             // the node has not said a word about Primary yet

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".receive-checking")), TimeSpan.FromSeconds(10));
        Assert.Equal("Primary", page.WalletNamed());
        Assert.DoesNotContain(savingsAddr, page.Markup);
        Assert.Empty(page.Rows());
        Assert.Empty(page.FindAll(".qr-panel"));
        Assert.True(page.GenerateButton().HasAttribute("disabled"));

        nodeAnswers.SetResult();
        await Task.Yield();
        ReceiveWorld.Settle(page);
        Assert.DoesNotContain(savingsAddr, page.Markup);
    }

    [Fact]
    public void A_slow_answer_about_the_wallet_that_was_left_is_not_painted_over_the_wallet_that_is_active()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var primaryOwn = w.Primary.Mint("primary-main");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];

        // The page starts checking Savings again and the node is slow about it...
        var savingsAnswers = new TaskCompletionSource();
        w.Line.Hold = (_, wallet) => wallet == "Savings" ? savingsAnswers.Task : null;
        w.Wallets.SetActive("Savings");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".receive-checking")));

        // ...the active wallet moves to Primary, which answers at once...
        w.Wallets.SetActive("Primary");
        page.WaitForAssertion(() => Assert.Equal(new[] { primaryOwn }, page.Rows()), TimeSpan.FromSeconds(10));

        // ...and then the answers about Savings arrive.
        var asked = w.Node.Of("getaddressinfo").Count(c => c.Wallet == "Savings");
        savingsAnswers.SetResult();
        // (Nothing is drawn when the late check is rightly thrown away, so this cannot wait for a render.)
        Assert.True(SpinWait.SpinUntil(() => w.Node.Of("getaddressinfo").Count(c => c.Wallet == "Savings") > asked, TimeSpan.FromSeconds(10)));
        Thread.Sleep(200);                                          // let the late check finish whatever it is going to do
        page.Render();

        Assert.Equal("Primary", page.WalletNamed());
        Assert.Equal(new[] { primaryOwn }, page.Rows());
        Assert.DoesNotContain(savingsAddr, page.Markup);
    }

    [Theory]
    [InlineData("td.addr-actions button:not(.qr-btn)")]             // Copy on a row
    [InlineData("button.qr-btn")]                                   // QR on a row
    public void Copy_and_QR_hand_out_nothing_once_the_wallet_on_screen_is_not_the_active_one(string button)
    {
        // The instant between the wallet changing and the page hearing of it.
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];
        Assert.Contains(savingsAddr, w.Savings.Keys);

        w.Wallets.MoveWithoutNotice("Primary");

        Assert.Empty(Copied(() => page.Find(button).Click()));
        Assert.Empty(page.FindAll(".qr-panel"));
        Assert.DoesNotContain("Address copied", page.Markup);
        page.WaitForAssertion(() => Assert.Contains("active wallet has changed", page.Find(".alert-danger").TextContent));
        // And the page catches up: it shows the wallet that is active now, with none of the old rows.
        page.WaitForAssertion(() => Assert.Equal("Primary", page.WalletNamed()), TimeSpan.FromSeconds(10));
        ReceiveWorld.Settle(page);
        Assert.DoesNotContain(savingsAddr, page.Markup);
    }

    [Fact]
    public void The_Copy_button_under_an_open_QR_code_hands_out_nothing_once_the_wallet_has_changed()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        page.Find("button.qr-btn").Click();

        w.Wallets.MoveWithoutNotice("Primary");

        Assert.Empty(Copied(() => page.Find(".qr-panel button.qr-copy").Click()));
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".qr-panel")));
    }

    [Fact]
    public void With_no_wallet_active_the_page_lists_nothing_and_offers_nothing()
    {
        using var w = new ReceiveWorld(active: null);
        var mine = w.Primary.Mint("rent");
        w.SaveOldList(("rent", mine));

        var page = w.OpenReceive();

        Assert.NotEmpty(page.FindAll(".receive-no-wallet"));
        Assert.Empty(page.Rows());
        Assert.DoesNotContain(mine, page.Markup);
        Assert.True(page.GenerateButton().HasAttribute("disabled"));
        Assert.True(page.SyncButton().HasAttribute("disabled"));
        Assert.Equal(new[] { ("rent", mine, (string?)null) }, w.Saved());   // untouched
    }

    // ---- a list saved by a released version ----

    [Fact]
    public async Task An_old_list_is_shared_out_by_each_wallets_own_answer_and_no_label_is_lost()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var p = w.Primary.Mint("");
        var s = w.Savings.Mint("");
        var stranger = Addr.Legacy(77);                              // nobody's: a wallet that is no longer here
        w.SaveOldList(("rent", p), ("holiday", s), ("old shop", stranger));

        var page = w.OpenReceive();

        Assert.Equal(new[] { p }, page.Rows());                     // was: all three, on every wallet
        Assert.Equal(new[] { "rent" }, page.Labels());
        Assert.DoesNotContain(s, page.Markup);
        Assert.DoesNotContain(stranger, page.Markup);
        Assert.Equal(new[] { ("rent", p, "Primary"), ("holiday", s, (string?)null), ("old shop", stranger, null) }, w.Saved());
        Assert.All(w.Node.Of("getaddressinfo"), c => Assert.Equal("Primary", c.Wallet));
        Assert.Contains("2 saved addresses are not shown", page.Find(".receive-unclaimed").TextContent);

        await w.Manager.ActivateAsync("Savings");
        page = w.OpenReceive();

        Assert.Equal(new[] { s }, page.Rows());
        Assert.Equal(new[] { "holiday" }, page.Labels());
        Assert.Equal(new[] { ("rent", p, "Primary"), ("holiday", s, "Savings"), ("old shop", stranger, (string?)null) }, w.Saved());
        Assert.Contains("1 saved address is not shown", page.Find(".receive-unclaimed").TextContent);
    }

    [Fact]
    public void Rows_no_wallet_owns_can_be_looked_at_without_their_full_address_and_are_deleted_only_when_the_user_says_so()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var p = w.Primary.Mint("");
        var stranger = Addr.Legacy(77);
        w.SaveOldList(("rent", p), ("old shop", stranger));
        var page = w.OpenReceive();

        Assert.Empty(page.FindAll(".unclaimed-table"));
        page.Find("button.unclaimed-show").Click();
        var shown = page.Find(".unclaimed-table").TextContent;
        Assert.Contains("old shop", shown);
        Assert.Contains(stranger[..8], shown);
        Assert.DoesNotContain(stranger, page.Markup);               // never whole: it is not an address to give out
        Assert.Empty(page.FindAll(".receive-unclaimed button.qr-btn"));

        page.Find("button.unclaimed-clear").Click();                // asks first
        Assert.Equal(2, w.Saved().Count);
        page.Find("button.unclaimed-clear-no").Click();
        Assert.Equal(2, w.Saved().Count);

        page.Find("button.unclaimed-clear").Click();
        page.Find("button.unclaimed-clear-yes").Click();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".receive-unclaimed")));
        Assert.Equal(new[] { ("rent", p, (string?)"Primary") }, w.Saved());
        Assert.Equal(new[] { p }, page.Rows());
    }

    [Fact]
    public void When_the_node_cannot_answer_nothing_is_shown_and_the_saved_list_is_left_exactly_as_it_was()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var p = w.Primary.Mint("");
        w.SaveOldList(("rent", p));
        var before = w.Storage.Data[ReceiveAddressStore.Key];
        w.Line.Fail = (method, _) => method == "getaddressinfo";

        var page = w.OpenReceive();

        Assert.Empty(page.Rows());
        Assert.DoesNotContain(p, page.Markup);
        Assert.Equal(before, w.Storage.Data[ReceiveAddressStore.Key]);

        w.Line.Fail = null;                                          // the node answers again
        page = w.OpenReceive();
        Assert.Equal(new[] { p }, page.Rows());
    }

    [Fact]
    public void A_row_of_this_wallet_the_node_cannot_answer_for_is_held_back_and_the_page_says_so()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var p = page.Rows()[0];
        w.Line.Fail = (method, _) => method == "getaddressinfo";

        page = w.OpenReceive();

        Assert.Empty(page.Rows());
        Assert.Contains("could not be checked", page.Find(".receive-unconfirmed").TextContent);
        Assert.Equal(new[] { ("", p, (string?)"Primary") }, w.Saved());     // still filed under its wallet
    }

    // ---- a wallet that is gone, and one made again under its name ----

    [Fact]
    public async Task Removing_a_wallet_removes_its_saved_addresses_and_a_new_wallet_of_that_name_is_offered_none_of_them()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var oldSavingsAddr = page.Rows()[0];
        await w.Manager.ActivateAsync("Primary");
        page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var primaryAddr = page.Rows()[0];

        Assert.Equal(WalletOpResult.Completed, await w.Manager.RemoveAsync("Savings"));

        Assert.False(Directory.Exists(Path.Combine(w.DataDir, "Savings")));
        Assert.Equal(new[] { ("", primaryAddr, (string?)"Primary") }, w.Saved());   // was: Savings' address stayed, and Copy handed it out

        // Later a wallet is created under the same name: other keys.
        w.MakeSavingsAgain();
        await w.Manager.ActivateAsync("Savings");
        page = w.OpenReceive();
        Assert.Equal("Savings", page.WalletNamed());
        Assert.Empty(page.Rows());
        Assert.DoesNotContain(oldSavingsAddr, page.Markup);
    }

    [Fact]
    public void Rows_filed_under_a_name_are_not_offered_to_a_different_wallet_that_now_has_that_name()
    {
        // The wallet's folder was deleted and a wallet of the same name created, without this app:
        // the rows are still filed under "Savings", and the keys behind them are gone.
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var oldSavingsAddr = page.Rows()[0];
        page.FindAll("table.addr-table tbody tr input.label-input")[0].Change("rent");
        page.WaitForAssertion(() => Assert.Equal(new[] { ("rent", oldSavingsAddr, (string?)"Savings") }, w.Saved()));

        var remade = w.MakeSavingsAgain();
        var remadeOwn = remade.Mint("fresh");
        page = w.OpenReceive();

        Assert.Equal(new[] { remadeOwn }, page.Rows());
        Assert.DoesNotContain(oldSavingsAddr, page.Markup);
        // The old row is kept with its label, owned by nobody, where the user can see and clear it.
        Assert.Contains(("rent", oldSavingsAddr, (string?)null), w.Saved());
        Assert.Contains("1 saved address is not shown", page.Find(".receive-unclaimed").TextContent);
    }

    // ---- sync, labels and new addresses go to the wallet on screen and nowhere else ----

    [Fact]
    public async Task Each_wallets_empty_list_fills_itself_from_its_own_wallet_the_first_time_it_is_seen()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var savingsOwn = w.Savings.Mint("savings-main");
        var primaryOwn = w.Primary.Mint("primary-main");

        var page = w.OpenReceive();
        Assert.Equal(new[] { savingsOwn }, page.Rows());

        await w.Manager.ActivateAsync("Primary");
        page = w.OpenReceive();
        Assert.Equal(new[] { primaryOwn }, page.Rows());            // was: still Savings' address, and Primary's never pulled in
        Assert.Equal(new[] { "primary-main" }, page.Labels());
    }

    [Fact]
    public async Task Sync_from_wallet_adds_what_the_active_wallet_has_and_touches_no_other_wallets_rows()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var primaryAddr = page.Rows()[0];
        await w.Manager.ActivateAsync("Savings");
        page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];
        var madeByRpc = w.Savings.Mint("made by rpc");
        w.Savings.Book[primaryAddr] = ("someone I pay", "send");     // an address-book entry in Savings for a foreign address
        var callsBefore = w.Node.Calls.Count;

        page.SyncButton().Click();
        page.WaitForAssertion(() => Assert.Equal(2, page.Rows().Count), TimeSpan.FromSeconds(10));

        Assert.Equal(new[] { savingsAddr, madeByRpc }, page.Rows());
        Assert.Contains("Added 1 address the wallet already owned.", page.Markup);
        Assert.DoesNotContain(primaryAddr, page.Markup);
        Assert.Equal(
            new[] { ("", savingsAddr, (string?)"Savings"), ("", primaryAddr, "Primary"), ("made by rpc", madeByRpc, "Savings") },
            w.Saved());
        List<ModelNode.Call> during;
        lock (w.Node.Calls) during = w.Node.Calls.Skip(callsBefore).ToList();
        Assert.All(during.Where(c => c.Method is "listlabels" or "getaddressesbylabel" or "getaddressinfo"), c => Assert.Equal("Savings", c.Wallet));

        page.SyncButton().Click();
        page.WaitForAssertion(() => Assert.Contains("Already in sync", page.Markup), TimeSpan.FromSeconds(10));
        Assert.Equal(2, page.Rows().Count);
    }

    [Fact]
    public void A_label_edit_is_sent_to_the_wallet_on_screen_and_saved_on_that_wallets_row()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];

        page.FindAll("table.addr-table tbody tr input.label-input")[0].Change("  rent ");
        page.WaitForAssertion(() => Assert.Single(w.Node.Of("setlabel")));

        var setlabel = Assert.Single(w.Node.Of("setlabel"));
        Assert.Equal("Savings", setlabel.Wallet);
        Assert.Equal(new[] { savingsAddr, "rent" }, setlabel.Params);
        Assert.Equal(("rent", "receive"), w.Savings.Book[savingsAddr]);
        page.WaitForAssertion(() => Assert.Equal(new[] { ("rent", savingsAddr, (string?)"Savings") }, w.Saved()));
        Assert.Empty(page.FindAll(".alert-danger"));
    }

    [Fact]
    public void A_label_edit_made_after_the_wallet_changed_under_the_page_is_not_sent_anywhere()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var page = w.OpenReceive();
        page.Generate(rowsAfter: 1);
        var savingsAddr = page.Rows()[0];

        w.Wallets.MoveWithoutNotice("Primary");
        page.FindAll("table.addr-table tbody tr input.label-input")[0].Change("rent");

        page.WaitForAssertion(() => Assert.Contains("active wallet has changed", page.Find(".alert-danger").TextContent));
        Assert.Empty(w.Node.Of("setlabel"));                        // was: setlabel to Primary, which filed Savings' address as a "send" entry
        Assert.DoesNotContain(savingsAddr, w.Primary.Book.Keys);
        Assert.Equal(new[] { ("", savingsAddr, (string?)"Savings") }, w.Saved());
    }

    [Fact]
    public void A_new_address_is_saved_under_the_wallet_that_made_it_and_shown_first()
    {
        using var w = new ReceiveWorld(active: "Savings");
        var older = w.Savings.Mint("older");
        var page = w.OpenReceive();
        Assert.Equal(new[] { older }, page.Rows());

        page.Find(".gen-row input.label-input").Change("new one");
        page.Generate(rowsAfter: 2);

        var fresh = page.Rows()[0];
        Assert.Contains(fresh, w.Savings.Keys);
        Assert.Equal("Savings", w.Node.Of("getnewaddress").Last().Wallet);
        Assert.Equal(new[] { ("new one", fresh, (string?)"Savings"), ("older", older, "Savings") }, w.Saved());
        Assert.Contains("latest", page.Find("table.addr-table tbody tr").ClassList);
    }

    [Fact]
    public void An_address_the_wallet_on_screen_does_not_confirm_is_neither_listed_nor_saved()
    {
        // The node hands back an address that is not this wallet's (it was made in another wallet
        // in the instant the active wallet changed, or the answer is simply wrong).
        using var w = new ReceiveWorld(active: "Savings");
        var notSavings = w.Primary.Mint("");
        var service = Substitute.For<IReceiveAddressService>();
        service.DefaultKindAsync().ReturnsForAnyArgs(BlazecoinAddressKind.Legacy);
        service.NewAsync("", BlazecoinAddressKind.Legacy).ReturnsForAnyArgs(new ReceiveAddressResult(notSavings, BlazecoinAddressKind.Legacy, null, false));
        w.AddressService = service;
        var page = w.OpenReceive();

        page.GenerateButton().Click();

        page.WaitForAssertion(() => Assert.Contains("did not confirm", page.Find(".alert-danger").TextContent), TimeSpan.FromSeconds(10));
        Assert.Empty(page.Rows());
        Assert.DoesNotContain(notSavings, page.Markup);
        Assert.Empty(w.Saved());
    }

    [Fact]
    public void An_address_and_a_label_are_shown_as_text_never_as_markup()
    {
        using var w = new ReceiveWorld(active: "Primary");
        var p = w.Primary.Mint("");
        w.SaveOldList(("<img src=x onerror=alert(1)>", p), ("<b>bold</b>", "<script>alert(2)</script>"));

        var page = w.OpenReceive();
        page.Find("button.unclaimed-show").Click();

        Assert.Empty(page.FindAll("img[src=x]"));
        Assert.Empty(page.FindAll(".receive-content script"));
        Assert.Empty(page.FindAll(".unclaimed-table b"));
        Assert.Equal(new[] { "<img src=x onerror=alert(1)>" }, page.Labels());
    }
}
